using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace NexoLoL.Desktop;

// Seletor de janelas do Transmitir: miniaturas das janelas abertas, o LoL no topo como recomendado
// e o resto embaixo. Substitui o seletor do navegador, que misturava tudo e era difícil de ler.
public partial class MainWindow
{
    List<SharedWindow> pickerWindows = [];
    readonly Dictionary<nint, (Image Image, TextBlock Placeholder)> pickerThumbs = [];
    int pickerGeneration;

    void OpenPicker()
    {
        streamPicking = true;
        pickerWindows = WindowList.Open();
        RenderStream();
        _ = LoadPickerThumbnails(++pickerGeneration);
    }

    void ClosePicker()
    {
        streamPicking = false;
        pickerThumbs.Clear();
        RenderStream();
    }

    async Task LoadPickerThumbnails(int generation)
    {
        foreach (var window in pickerWindows.ToList())
        {
            // PrintWindow pode demorar em janela travada; fora da thread da tela para não congelar o Bardola.
            var thumb = await Task.Run(() => WindowList.Thumbnail(window.Handle, 360));
            if (generation != pickerGeneration || !streamPicking) return;
            if (!pickerThumbs.TryGetValue(window.Handle, out var card)) continue;
            if (thumb is not null) { card.Image.Source = thumb; card.Placeholder.Visibility = Visibility.Collapsed; }
            else if (!WindowList.IsMinimized(window.Handle)) card.Placeholder.Text = "Sem miniatura. A imagem aparece quando a transmissão começar.";
        }
    }

    UIElement BuildPicker()
    {
        var root = new DockPanel();

        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 16) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
        actions.Children.Add(Button("Atualizar lista", OpenPicker));
        actions.Children.Add(Button("Cancelar", CancelPicker));
        DockPanel.SetDock(actions, Dock.Right);
        head.Children.Add(actions);
        var titles = new StackPanel();
        titles.Children.Add(Text(streamState == StreamState.Live ? "TROCAR JANELA · QUEM ASSISTE CONTINUA CONECTADO" : "ESCOLHA A JANELA PARA COMEÇAR", 10, true, Accent));
        titles.Children.Add(Text("O que seus amigos vão ver", 22, true, top: 6));
        titles.Children.Add(Text("Só a janela escolhida aparece, com o som dela. Notificações, o Discord e o resto da tela ficam de fora.", 12, false, Muted, 4));
        head.Children.Add(titles);
        DockPanel.SetDock(head, Dock.Top);
        root.Children.Add(head);

        var list = new StackPanel();
        var league = pickerWindows.Where(w => w.IsLeagueGame || w.IsLeagueClient).ToList();
        var others = pickerWindows.Except(league).ToList();
        if (league.Count > 0)
        {
            list.Children.Add(Text("RECOMENDADO · LEAGUE OF LEGENDS", 10, true, Theme("patina")));
            var row = new WrapPanel { Margin = new Thickness(0, 10, 0, 18) };
            foreach (var w in league) row.Children.Add(PickerCard(w, 360, recommended: true));
            list.Children.Add(row);
        }
        else
        {
            list.Children.Add(Text("O LoL não está aberto. Abra o cliente e clique em \"Atualizar lista\", ou escolha outra janela.", 12, false, Theme("latao"), 0));
            list.Children.Add(new Border { Height = 18 });
        }
        list.Children.Add(Text(league.Count > 0 ? "OUTRAS JANELAS" : "JANELAS ABERTAS", 10, true, Muted));
        var grid = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        foreach (var w in others) grid.Children.Add(PickerCard(w, 228, recommended: false));
        list.Children.Add(grid);
        if (others.Count == 0) list.Children.Add(Text("Nenhuma outra janela aberta.", 12, false, Muted, 8));

        root.Children.Add(new ScrollViewer { Content = list });
        var card = Card(root);
        card.CornerRadius = new CornerRadius(3);
        card.Margin = new Thickness(0);
        Grid.SetRowSpan(card, 2); Grid.SetColumnSpan(card, 3);
        return card;
    }

    Button PickerCard(SharedWindow window, double width, bool recommended)
    {
        double height = Math.Round(width * 9 / 16);
        var image = new Image { Stretch = Stretch.Uniform, Width = width, Height = height };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        var placeholder = Text(WindowList.IsMinimized(window.Handle) ? "Minimizada: a imagem aparece quando você restaurar a janela." : "Carregando miniatura…",
            11, false, Muted);
        placeholder.HorizontalAlignment = HorizontalAlignment.Center; placeholder.VerticalAlignment = VerticalAlignment.Center;
        placeholder.TextAlignment = TextAlignment.Center; placeholder.Margin = new Thickness(16);
        pickerThumbs[window.Handle] = (image, placeholder);
        var stage = new Grid { Width = width, Height = height, Background = Theme("noite") };
        stage.Children.Add(placeholder);
        stage.Children.Add(image);
        if (recommended)
        {
            var tag = new Border
            {
                Background = Theme("patina"), CornerRadius = new CornerRadius(3), Padding = new Thickness(7, 3, 7, 3), Margin = new Thickness(8),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                Child = Text("RECOMENDADO", 9, true, Theme("on-patina"))
            };
            stage.Children.Add(tag);
        }
        bool current = sharedWindow?.Handle == window.Handle;
        var body = new StackPanel { Width = width };
        body.Children.Add(new Border { Child = stage, BorderBrush = Theme("linha"), BorderThickness = new Thickness(0, 0, 0, 1) });
        var name = Text(window.IsLeagueGame ? "Partida do LoL" : window.IsLeagueClient ? "Cliente do LoL" : window.Title, recommended ? 14 : 12, true, top: 8);
        name.TextWrapping = TextWrapping.NoWrap; name.TextTrimming = TextTrimming.CharacterEllipsis; name.Margin = new Thickness(10, 8, 10, 0);
        body.Children.Add(name);
        string detail = window.IsDiscord ? $"{window.ProcessName} · sem som (Discord fica de fora)"
            : current ? $"{window.ProcessName} · transmitindo agora" : window.ProcessName;
        var sub = Text(detail, 11, false, window.IsDiscord ? Theme("latao") : current ? Theme("patina") : Muted, 2);
        sub.TextWrapping = TextWrapping.NoWrap; sub.TextTrimming = TextTrimming.CharacterEllipsis; sub.Margin = new Thickness(10, 2, 10, 10);
        body.Children.Add(sub);

        var button = Button("", () => PickWindow(window));
        button.Content = body;
        button.Padding = new Thickness(0);
        button.Margin = new Thickness(0, 0, 12, 12);
        button.Background = Theme("noite-controle");
        button.BorderThickness = new Thickness(1);
        button.BorderBrush = Theme(recommended || current ? "patina-escura" : "linha");
        button.ToolTip = window.Title;
        System.Windows.Automation.AutomationProperties.SetName(button, $"Transmitir {window.Title}");
        return button;
    }

    void CancelPicker()
    {
        if (streamState == StreamState.Starting && sharedWindow is null)
        {
            streamState = StreamState.Idle;
            streamMessage = "Nenhuma janela escolhida.";
            streamMessageBad = false;
        }
        ClosePicker();
    }
}
