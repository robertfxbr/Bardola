using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace NexoLoL.Desktop;

// Janela escolhida para transmitir: o identificador vem do seletor do navegador ("window:<hwnd>:0")
// e daqui saem o programa dono da janela e o som só desse programa.
internal sealed record SharedWindow(nint Handle, uint ProcessId, string ProcessName, string Title)
{
    // O Discord nunca entra no som da transmissão: quem assiste costuma estar na call.
    public bool IsDiscord => ProcessName.StartsWith("Discord", StringComparison.OrdinalIgnoreCase);
    public bool IsLeagueClient => ProcessName.StartsWith("LeagueClient", StringComparison.OrdinalIgnoreCase);
    public bool IsLeagueGame => ProcessName.Equals("League of Legends", StringComparison.OrdinalIgnoreCase);

    public static SharedWindow? FromHandle(nint handle)
    {
        if (handle == 0 || !IsWindow(handle)) return null;
        GetWindowThreadProcessId(handle, out uint pid);
        if (pid == 0) return null;
        string name;
        try { using var process = Process.GetProcessById((int)pid); name = process.ProcessName; }
        catch (ArgumentException) { return null; }
        var title = new StringBuilder(256);
        GetWindowText(handle, title, title.Capacity);
        return new SharedWindow(handle, pid, name, title.ToString());
    }

    [DllImport("user32")] static extern bool IsWindow(nint hwnd);
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetWindowText(nint hwnd, StringBuilder text, int max);
}

// Som de um único programa (e dos processos filhos dele), em float32 estéreo a 48 kHz.
// Usa a captura por processo do Windows; outros apps, inclusive o Discord, ficam fora.
internal sealed class WindowAudio : IDisposable
{
    readonly WasapiRecorder recorder;
    WindowAudio(WasapiRecorder recorder) => this.recorder = recorder;

    public static async Task<WindowAudio> StartAsync(uint processId, Action<byte[]> received)
    {
        var recorder = await new WasapiRecorderBuilder()
            .WithProcessLoopback(processId, ProcessLoopbackMode.IncludeTargetProcessTree)
            .WithFormat(WaveFormat.CreateIeeeFloatWaveFormat(48000, 2))
            .WithBufferLength(40)
            .BuildAsync();
        recorder.DataAvailable += (buffer, flags, _, _) =>
        {
            // Quando o Windows marca o trecho como silêncio, os bytes podem vir com lixo: manda zeros.
            byte[] copy = (flags & AudioClientBufferFlags.Silent) != 0 ? new byte[buffer.Length] : buffer.ToArray();
            if (copy.Length > 0) received(copy);
        };
        recorder.StartRecording();
        return new WindowAudio(recorder);
    }

    public void Dispose()
    {
        try { recorder.StopRecording(); } catch (COMException) { } catch (InvalidOperationException) { }
        recorder.Dispose();
    }
}
