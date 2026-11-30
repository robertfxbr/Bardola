using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace NexoLoL.Desktop;

// Transmitir: a pessoa escolhe uma janela, o Bardola manda imagem e som dessa janela direto para o
// navegador de até cinco amigos (WebRTC). O PeerJS só apresenta os dois lados; o vídeo não passa por servidor.
// Só funciona com o modo ghost desligado: ou você está escondido, ou está mostrando.
public partial class MainWindow
{
    const string ViewerPage = "https://robertfxbr.github.io/bardola/assistir/#";
    const int StreamLimit = 5;
    enum StreamState { Idle, Starting, Live }

    WebView2? streamView;
    Border? streamPreviewFrame;
    Grid? streamPreviewHost;
    bool streamViewReady;
    StreamState streamState;
    bool streamPaused;
    bool streamPicking;
    string streamId = "";
    DateTimeOffset streamStarted;
    SharedWindow? sharedWindow;
    WindowAudio? streamAudio;
    WindowCapture? streamCapture;
    CoreWebView2Environment? streamEnvironment;
    bool streamSound = true;
    string streamMessage = "";
    bool streamMessageBad;
    List<(string Id, string Name, DateTimeOffset Since)> streamViewers = [];
    readonly DispatcherTimer streamClock = new() { Interval = TimeSpan.FromSeconds(1) };
    bool streamClockWired;

    bool StreamLive => streamState != StreamState.Idle;

    void ShowStream(object sender, RoutedEventArgs e)
    {
        ShowPage(StreamPage, StreamNav, "Transmitir para os amigos", "AO VIVO POR LINK");
        RenderStream();
        _ = EnsureStreamView();
    }

    // ---------- WebView2 com a página interna ----------

    async Task<bool> EnsureStreamView()
    {
        if (streamViewReady) return true;
        if (streamView is not null) return false; // ainda iniciando
        streamView = new WebView2 { DefaultBackgroundColor = System.Drawing.Color.FromArgb(14, 15, 11) };
        streamPreviewHost?.Children.Add(streamView);
        try
        {
            string web = Path.Combine(dataRoot, "transmissao");
            Directory.CreateDirectory(web);
            using (var page = typeof(MainWindow).Assembly.GetManifestResourceStream("Bardola.Transmissao.emissor.html")
                ?? throw new FileNotFoundException("Página de transmissão ausente no pacote."))
            using (var file = File.Create(Path.Combine(web, "emissor.html")))
                await page.CopyToAsync(file);
            var options = new CoreWebView2EnvironmentOptions(
                "--autoplay-policy=no-user-gesture-required --disable-background-timer-throttling " +
                "--disable-renderer-backgrounding --disable-backgrounding-occluded-windows");
            var environment = await CoreWebView2Environment.CreateAsync(null, Path.Combine(dataRoot, "webview2"), options);
            await streamView.EnsureCoreWebView2Async(environment);
            streamEnvironment = environment;
            var core = streamView.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.SetVirtualHostNameToFolderMapping("bardola.local", web, CoreWebView2HostResourceAccessKind.Deny);
            core.WebMessageReceived += StreamMessage;
            var loaded = new TaskCompletionSource<bool>();
            void Done(object? s, CoreWebView2NavigationCompletedEventArgs a) { core.NavigationCompleted -= Done; loaded.TrySetResult(a.IsSuccess); }
            core.NavigationCompleted += Done;
            core.Navigate("https://bardola.local/emissor.html");
            if (!await loaded.Task) throw new IOException("A página de transmissão não abriu.");
            streamViewReady = true;
            return true;
        }
        catch (WebView2RuntimeNotFoundException)
        {
            SetStreamMessage("Falta o Microsoft Edge WebView2 neste Windows. Instale o WebView2 Runtime e abra o Bardola de novo.", true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            SetStreamMessage("Não foi possível preparar a transmissão: " + e.Message, true);
        }
        streamPreviewHost?.Children.Remove(streamView);
        streamView.Dispose();
        streamView = null;
        return false;
    }

    void PostToStream(object message)
    {
        if (streamViewReady) streamView!.CoreWebView2.PostWebMessageAsString(JsonSerializer.Serialize(message));
    }

    void StreamMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        JsonElement m;
        try { m = JsonDocument.Parse(e.TryGetWebMessageAsString()).RootElement; }
        catch (JsonException) { return; }
        switch (m.GetProperty("tipo").GetString())
        {
            case "pronta":
                if (!m.GetProperty("peerjs").GetBoolean()) SetStreamMessage("Sem internet para carregar a transmissão. Verifique a conexão.", true);
                else if (!m.GetProperty("gerador").GetBoolean()) SetStreamMessage("O WebView2 deste Windows está desatualizado para transmitir. Atualize o Microsoft Edge e abra o Bardola de novo.", true);
                break;
            case "no-ar":
                streamState = StreamState.Live;
                streamStarted = DateTimeOffset.Now;
                SetStreamMessage("No ar. Mande o link para os amigos.", false);
                break;
            case "amigos":
                streamViewers = m.GetProperty("lista").EnumerateArray()
                    .Select(a => (a.GetProperty("id").GetString() ?? "", a.GetProperty("nome").GetString() ?? "Amigo",
                        DateTimeOffset.FromUnixTimeMilliseconds(a.GetProperty("desde").GetInt64()).ToLocalTime()))
                    .ToList();
                RenderStream();
                break;
            case "erro":
                SetStreamMessage(m.GetProperty("texto").GetString() ?? "Erro na transmissão.", true);
                if (streamState == StreamState.Starting) StopStreamLocally();
                break;
            case "fim":
                StopStreamLocally();
                break;
        }
        UpdateLiveBadge();
    }

    // ---------- Começar, trocar, pausar, encerrar ----------

    async Task StartStream()
    {
        if (preferences.GhostMode || StreamLive) return;
        if (!WindowCapture.Supported) { SetStreamMessage("Este Windows não permite capturar janelas. Atualize para o Windows 10 2004 ou mais novo.", true); return; }
        if (!await EnsureStreamView()) return;
        streamState = StreamState.Starting;
        streamPaused = false;
        streamViewers = [];
        sharedWindow = null;
        streamId = "bardola-" + RandomNumberGenerator.GetString("abcdefghijkmnpqrstuvwxyz23456789", 10);
        streamMessage = "";
        OpenPicker();
    }

    void ChooseAnotherWindow()
    {
        if (!StreamLive) return;
        OpenPicker();
    }

    void PickWindow(SharedWindow window)
    {
        if (!StreamLive) { ClosePicker(); return; }
        // A janela pode ter fechado entre abrir o seletor e clicar.
        var chosen = SharedWindow.FromHandle(window.Handle);
        if (chosen is null) { streamMessage = "Essa janela já foi fechada. Escolha outra."; streamMessageBad = true; OpenPicker(); return; }
        WindowCapture capture;
        try { capture = WindowCapture.Start(chosen.Handle, SendFrame); }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or ArgumentException or InvalidOperationException or UnauthorizedAccessException)
        {
            streamMessage = "O Windows não deixou capturar essa janela. Escolha outra.";
            streamMessageBad = true;
            OpenPicker();
            return;
        }
        capture.Paused = streamPaused;
        capture.Closed += () => Dispatcher.BeginInvoke(() =>
        {
            if (streamCapture != capture) return;
            SetStreamMessage("A janela transmitida foi fechada. Use \"Trocar janela\" para escolher outra; quem assiste continua conectado.", true);
        });
        var old = streamCapture;
        streamCapture = capture;
        old?.Dispose();
        streamPicking = false;
        if (streamState == StreamState.Starting)
        {
            streamMessage = "Conectando…";
            PostToStream(new { tipo = "iniciar", id = streamId });
        }
        else streamMessage = "Janela trocada. Quem está assistindo já vê a nova.";
        streamMessageBad = false;
        _ = SwitchStreamWindow(chosen);
    }

    // ---------- Quadros: captura -> memória compartilhada -> página ----------
    // Três áreas de memória compartilhadas com a página se revezam. A captura copia o quadro para a próxima
    // área e avisa a página com "F<geração>:<área>:<largura>:<altura>:<passo>". Quando a janela cresce além
    // do espaço reservado, as áreas são recriadas com uma geração nova e a página descarta as antigas.

    const int FrameSlots = 3;
    readonly object frameLock = new();
    readonly CoreWebView2SharedBuffer?[] frameBuffers = new CoreWebView2SharedBuffer?[FrameSlots];
    readonly nint[] framePointers = new nint[FrameSlots];
    ulong frameSlotSize;
    int frameGeneration, nextFrameSlot, framesPending;
    bool frameResizeQueued;

    // Roda na thread da captura, não na da tela.
    void SendFrame(nint pixels, int width, int height, int stride)
    {
        ulong needed = (ulong)stride * (ulong)height;
        lock (frameLock)
        {
            if (frameSlotSize < needed)
            {
                if (!frameResizeQueued) { frameResizeQueued = true; Dispatcher.BeginInvoke(() => AllocateFrameSlots(needed)); }
                return;
            }
            // A página ainda não consumiu os anteriores: descarta este quadro para não acumular atraso.
            if (framesPending >= FrameSlots - 1) return;
            int slot = nextFrameSlot;
            nextFrameSlot = (nextFrameSlot + 1) % FrameSlots;
            unsafe { Buffer.MemoryCopy((void*)pixels, (void*)framePointers[slot], (long)frameSlotSize, (long)needed); }
            framesPending++;
            string message = $"F{frameGeneration}:{slot}:{width}:{height}:{stride}";
            Dispatcher.BeginInvoke(() =>
            {
                lock (frameLock) framesPending = Math.Max(0, framesPending - 1);
                if (streamViewReady && streamCapture is not null) streamView!.CoreWebView2.PostWebMessageAsString(message);
            });
        }
    }

    void AllocateFrameSlots(ulong needed)
    {
        lock (frameLock)
        {
            frameResizeQueued = false;
            if (!streamViewReady || streamEnvironment is null || streamCapture is null) return;
            ReleaseFrameSlots();
            frameGeneration++;
            // Folga de 25%, arredondada para 1 MB: redimensionar a janela aos poucos não recria as áreas a cada quadro.
            ulong size = (needed + needed / 4 + 0xFFFFF) & ~0xFFFFFUL;
            try
            {
                for (int i = 0; i < FrameSlots; i++)
                {
                    var buffer = streamEnvironment.CreateSharedBuffer(size);
                    frameBuffers[i] = buffer;
                    framePointers[i] = buffer.Buffer;
                    streamView!.CoreWebView2.PostSharedBufferToScript(buffer, CoreWebView2SharedBufferAccess.ReadOnly,
                        $"{{\"geracao\":{frameGeneration},\"area\":{i}}}");
                }
                frameSlotSize = size;
            }
            catch (Exception e) when (e is System.Runtime.InteropServices.COMException or OutOfMemoryException or ArgumentException)
            {
                ReleaseFrameSlots();
            }
        }
    }

    void ReleaseFrameSlots()
    {
        for (int i = 0; i < FrameSlots; i++) { frameBuffers[i]?.Dispose(); frameBuffers[i] = null; framePointers[i] = 0; }
        frameSlotSize = 0;
        framesPending = 0;
    }

    void StopCapture()
    {
        streamCapture?.Dispose();
        streamCapture = null;
        lock (frameLock) ReleaseFrameSlots();
    }

    async Task SwitchStreamWindow(SharedWindow? window)
    {
        streamAudio?.Dispose();
        streamAudio = null;
        sharedWindow = window;
        RenderStream();
        if (window is null || !streamSound || window.IsDiscord) return;
        try
        {
            var audio = await WindowAudio.StartAsync(window.ProcessId, bytes =>
                Dispatcher.BeginInvoke(() => { if (streamViewReady && StreamLive && !streamPaused) streamView!.CoreWebView2.PostWebMessageAsString("A" + Convert.ToBase64String(bytes)); }));
            // Enquanto o som abria, a pessoa pode ter trocado de janela ou encerrado.
            if (sharedWindow != window || !StreamLive || !streamSound) audio.Dispose();
            else { streamAudio?.Dispose(); streamAudio = audio; }
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidOperationException or NotSupportedException or UnauthorizedAccessException or ArgumentException)
        {
            SetStreamMessage("A imagem está no ar, mas o Windows não liberou o som deste app (requer Windows 10 2004 ou mais novo).", true);
        }
    }

    void SetStreamSound(bool enabled)
    {
        streamSound = enabled;
        if (StreamLive) _ = SwitchStreamWindow(sharedWindow);
        RenderStream();
    }

    void PauseStream()
    {
        streamPaused = !streamPaused;
        if (streamCapture is not null) streamCapture.Paused = streamPaused;
        PostToStream(new { tipo = "pausar", valor = streamPaused });
        SetStreamMessage(streamPaused ? "Pausado: a imagem congela e o som some, mas o link continua valendo." : "De volta ao ar.", false);
    }

    void StopStream()
    {
        if (!StreamLive) return;
        PostToStream(new { tipo = "encerrar" });
        SetStreamMessage("Encerrando…", false);
        // A página responde com "fim"; se não responder, encerra mesmo assim.
        Dispatcher.InvokeAsync(async () => { await Task.Delay(1500); if (StreamLive) StopStreamLocally(); });
    }

    void StopStreamLocally()
    {
        StopCapture();
        streamAudio?.Dispose();
        streamAudio = null;
        streamState = StreamState.Idle;
        streamPaused = false;
        sharedWindow = null;
        streamViewers = [];
        streamPicking = false;
        if (!streamMessageBad) streamMessage = "Transmissão encerrada.";
        UpdateLiveBadge();
        RenderStream();
    }

    // Ligar o ghost encerra a transmissão; a pessoa confirma antes.
    bool ConfirmGhostDuringStream()
    {
        if (!StreamLive) return true;
        int viewers = streamViewers.Count;
        var answer = MessageBox.Show(this,
            $"Ligar o modo ghost encerra a transmissão.{(viewers > 0 ? $" {(viewers == 1 ? "Seu amigo verá" : $"Seus {viewers} amigos verão")} \"Transmissão encerrada\"." : "")}\n\nEncerrar e ligar o ghost?",
            "Bardola", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return false;
        StopStream();
        return true;
    }

    void StopStreamOnClose()
    {
        streamClock.Stop();
        StopCapture();
        streamAudio?.Dispose();
        streamView?.Dispose();
    }

    // ---------- Tela ----------

    void SetStreamMessage(string text, bool bad)
    {
        streamMessage = text;
        streamMessageBad = bad;
        RenderStream();
    }

    void UpdateLiveBadge()
    {
        bool live = streamState == StreamState.Live;
        LiveBadge.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
        StreamNav.Content = live ? "Transmitir ●" : "Transmitir";
        if (live)
        {
            var elapsed = DateTimeOffset.Now - streamStarted;
            LiveBadgeText.Text = $"{streamViewers.Count} assistindo · {(elapsed.TotalHours >= 1 ? elapsed.ToString(@"h\:mm\:ss") : elapsed.ToString(@"mm\:ss"))}";
        }
        if (!streamClockWired)
        {
            streamClockWired = true;
            streamClock.Tick += (_, _) => { UpdateLiveBadge(); if (StreamPage.Visibility == Visibility.Visible) RefreshStreamClock(); };
        }
        if (live) streamClock.Start(); else streamClock.Stop();
    }

    TextBlock? streamClockText;
    TextBlock? streamHint;
    void RefreshStreamClock()
    {
        if (streamClockText is not null && streamState == StreamState.Live)
        {
            var elapsed = DateTimeOffset.Now - streamStarted;
            streamClockText.Text = elapsed.TotalHours >= 1 ? elapsed.ToString(@"h\:mm\:ss") : elapsed.ToString(@"mm\:ss");
        }
        // Escolheu o cliente do LoL e a partida abriu: a janela da partida é outra.
        if (streamHint is not null)
        {
            bool gameOpen = sharedWindow?.IsLeagueClient == true && Process.GetProcessesByName("League of Legends").Length > 0;
            streamHint.Visibility = gameOpen ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    void RenderStream()
    {
        if (StreamPage.Visibility != Visibility.Visible && streamPreviewFrame is not null) { UpdateLiveBadge(); return; }
        bool live = streamState == StreamState.Live;

        if (streamPreviewFrame is null)
        {
            streamPreviewHost = new Grid();
            streamPreviewFrame = new Border
            {
                BorderBrush = Theme("linha"), BorderThickness = new Thickness(1), Background = Theme("noite"),
                Child = streamPreviewHost, VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Left
            };
        }
        // A prévia (WebView2) fica sempre no mesmo lugar da árvore: tirar e recolocar o controle derruba o navegador.
        // Só os outros blocos são recriados.
        foreach (var child in StreamPage.Children.OfType<UIElement>().Where(c => c != streamPreviewFrame).ToList()) StreamPage.Children.Remove(child);
        StreamPage.RowDefinitions.Clear(); StreamPage.ColumnDefinitions.Clear();
        StreamPage.RowDefinitions.Add(new() { Height = GridLength.Auto });
        StreamPage.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        StreamPage.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        StreamPage.ColumnDefinitions.Add(new() { Width = new GridLength(12) });
        StreamPage.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        if (streamPreviewFrame.Parent is null) StreamPage.Children.Add(streamPreviewFrame);

        // Seletor aberto: ocupa a página. A prévia some enquanto isso, porque o WebView2 sempre
        // é desenhado por cima do resto e cobriria as miniaturas.
        if (streamPicking)
        {
            streamPreviewFrame.Visibility = Visibility.Collapsed;
            streamClockText = null; streamHint = null;
            StreamPage.Children.Add(BuildPicker());
            UpdateLiveBadge();
            return;
        }
        streamPreviewFrame.Visibility = Visibility.Visible;
        streamPreviewFrame.Width = 448; streamPreviewFrame.Height = 252;
        streamPreviewFrame.Margin = new Thickness(18, 18, 0, 18);
        Panel.SetZIndex(streamPreviewFrame, 10);

        // Palco: fundo do card (verde quando ao vivo) atrás da prévia e do texto.
        var stage = new Border
        {
            Background = Theme(live ? "patina-funda" : "noite-painel"), BorderBrush = Theme(live ? "patina-escura" : "linha"),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3), Margin = new Thickness(0, 0, 0, 12)
        };
        Grid.SetColumnSpan(stage, 3);
        StreamPage.Children.Add(stage);

        var info = new StackPanel { Margin = new Thickness(18, 18, 18, 30), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(info, 2);
        info.Children.Add(Text(live ? "● AO VIVO" + (sharedWindow is null ? "" : " · " + WindowLabel(sharedWindow)).ToUpperInvariant() : "AO VIVO POR LINK · ATÉ 5 AMIGOS",
            10, true, Theme(live ? "patina" : "latao")));
        if (live)
        {
            streamClockText = Text("00:00", 40, false, Theme("papiro"), 4);
            streamClockText.FontFamily = new FontFamily("Georgia");
            info.Children.Add(streamClockText);
            RefreshStreamClock();
        }
        else
        {
            streamClockText = null;
            info.Children.Add(Text("Transmitir para os amigos", 24, true, top: 6));
            info.Children.Add(Text("Sua janela vai direto do seu PC para o navegador deles. Quem tem o link assiste sem instalar nada.", 12, false, Muted, 6));
        }

        var buttons = new WrapPanel { Margin = new Thickness(0, 16, 0, 0) };
        if (preferences.GhostMode)
        {
            info.Children.Add(Text("Você está no modo ghost. Ou você está escondido, ou está mostrando: desligue o ghost para transmitir.", 12, false, Theme("latao"), 12));
            var start = Button("◉ Escolher janela e começar", () => { });
            start.IsEnabled = false;
            buttons.Children.Add(Primary(start));
            buttons.Children.Add(Button("Desligar o ghost", () => { SetGhostMode(false); RenderStream(); }));
        }
        else if (!StreamLive)
        {
            buttons.Children.Add(Primary(Button("◉ Escolher janela e começar", () => _ = StartStream())));
        }
        else
        {
            if (live) buttons.Children.Add(Button("Trocar janela", ChooseAnotherWindow));
            if (live) buttons.Children.Add(Button(streamPaused ? "▶ Retomar" : "❚❚ Pausar", PauseStream));
            var stop = Button("■ Encerrar", StopStream);
            stop.Background = Theme("argila-funda"); stop.BorderBrush = Theme("argila");
            buttons.Children.Add(stop);
        }
        info.Children.Add(buttons);

        streamHint = Text("A partida abriu em outra janela. Use \"Trocar janela\" e escolha a janela da partida.", 12, false, Theme("latao"), 10);
        streamHint.Visibility = Visibility.Collapsed;
        info.Children.Add(streamHint);
        if (streamMessage != "") info.Children.Add(Text(streamMessage, 12, false, Theme(streamMessageBad ? "argila" : live ? "patina" : "papiro-apagado"), 10));
        StreamPage.Children.Add(info);


        // Linha de baixo: link e som | quem está assistindo
        var bottom = new Grid();
        bottom.ColumnDefinitions.Add(new()); bottom.ColumnDefinitions.Add(new() { Width = new GridLength(12) }); bottom.ColumnDefinitions.Add(new());
        Grid.SetRow(bottom, 1); Grid.SetColumnSpan(bottom, 3);

        var linkCard = new StackPanel();
        linkCard.Children.Add(Text("LINK", 10, true, Accent));
        string link = StreamLive && streamId != "" ? ViewerPage + streamId : "O link aparece quando você começar.";
        var linkRow = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        var copy = Button("Copiar", () => { try { Clipboard.SetText(link); SetStreamMessage("Link copiado. Cole no Discord ou no WhatsApp.", false); } catch (System.Runtime.InteropServices.COMException) { } });
        copy.IsEnabled = live; copy.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(copy, Dock.Right);
        linkRow.Children.Add(copy);
        linkRow.Children.Add(new TextBox { Text = link, IsReadOnly = true, Foreground = Theme(live ? "latao" : "papiro-apagado"), VerticalContentAlignment = VerticalAlignment.Center });
        linkCard.Children.Add(linkRow);
        linkCard.Children.Add(Text("Quem abrir o link assiste no navegador, sem baixar o Bardola. O link para de funcionar quando você encerra.", 11, false, Muted, 8));
        linkCard.Children.Add(SettingRow("Som da janela escolhida",
            sharedWindow?.IsDiscord == true ? "Esta janela é do Discord: o som dele nunca entra na transmissão."
            : "Só o som do app transmitido entra. O Discord fica sempre de fora, para a call não vazar.",
            streamSound, SetStreamSound));
        var left = Card(linkCard); left.CornerRadius = new CornerRadius(3); left.Margin = new Thickness(0);
        bottom.Children.Add(left);

        var people = new StackPanel();
        var head = new DockPanel();
        var count = Text($"{streamViewers.Count} de {StreamLimit}", 11, false, Muted); DockPanel.SetDock(count, Dock.Right);
        head.Children.Add(count); head.Children.Add(Text("QUEM ESTÁ ASSISTINDO", 10, true, Theme("patina")));
        people.Children.Add(head);
        foreach (var (id, name, since) in streamViewers)
        {
            var row = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
            var remove = Button("Remover", () => PostToStream(new { tipo = "remover", id }));
            remove.Background = Brushes.Transparent; remove.Padding = new Thickness(10, 4, 10, 4); remove.Margin = new Thickness(0);
            DockPanel.SetDock(remove, Dock.Right); row.Children.Add(remove);
            var who = new StackPanel();
            who.Children.Add(Text(name, 12, true));
            who.Children.Add(Text("entrou às " + since.ToString("HH:mm"), 11, false, Muted));
            row.Children.Add(who);
            people.Children.Add(row);
        }
        if (streamViewers.Count == 0)
            people.Children.Add(Text(live ? "Ninguém ainda. Assim que alguém abrir o link, aparece aqui." : "Até 5 amigos podem assistir ao mesmo tempo.", 12, false, Muted, 10));
        var right = Card(people); right.CornerRadius = new CornerRadius(3); right.Margin = new Thickness(0);
        Grid.SetColumn(right, 2);
        bottom.Children.Add(right);
        StreamPage.Children.Add(bottom);
        UpdateLiveBadge();
    }

    static string WindowLabel(SharedWindow window) =>
        window.IsLeagueGame ? "partida do LoL" : window.IsLeagueClient ? "cliente do LoL" :
        window.Title.Length is > 0 and <= 40 ? window.Title : window.ProcessName;

    static Button Primary(Button button)
    {
        button.Background = Theme("latao"); button.BorderBrush = Theme("latao"); button.Foreground = Theme("on-latao");
        return button;
    }
}
