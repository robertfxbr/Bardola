using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace NexoLoL.Desktop;

// Janelas que podem ser transmitidas: visíveis, com título, de outros programas.
// O LoL (cliente e partida) vem primeiro, porque é o que quase sempre se transmite.
internal static class WindowList
{
    public static List<SharedWindow> Open()
    {
        var found = new List<SharedWindow>();
        uint self = (uint)Environment.ProcessId;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || GetWindow(hwnd, 4 /* GW_OWNER */) != 0) return true;
            if ((GetWindowLongPtrW(hwnd, -20 /* GWL_EXSTYLE */) & 0x80 /* WS_EX_TOOLWINDOW */) != 0) return true;
            if (DwmGetWindowAttribute(hwnd, 14 /* DWMWA_CLOAKED */, out int cloaked, 4) == 0 && cloaked != 0) return true;
            if (GetWindowTextLengthW(hwnd) == 0 || !GetWindowRect(hwnd, out var r) || r.Right - r.Left < 160 || r.Bottom - r.Top < 120) return true;
            var window = SharedWindow.FromHandle(hwnd);
            if (window is null || window.ProcessId == self) return true;
            if (window.ProcessName is "explorer" && window.Title is "Program Manager") return true;
            if (window.ProcessName is "TextInputHost" or "ApplicationFrameHost" or "ShellExperienceHost" or "SearchHost" or "StartMenuExperienceHost") return true;
            found.Add(window);
            return true;
        }, 0);
        return found.OrderByDescending(w => w.IsLeagueGame).ThenByDescending(w => w.IsLeagueClient).ToList();
    }

    public static bool IsMinimized(nint hwnd) => IsIconic(hwnd);

    // Miniatura estática da janela (PrintWindow). Jogos em tela cheia exclusiva podem sair pretos.
    public static BitmapSource? Thumbnail(nint hwnd, int maxWidth)
    {
        if (IsIconic(hwnd) || !GetWindowRect(hwnd, out var r)) return null;
        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        if (w <= 0 || h <= 0 || w > 8000 || h > 8000) return null;
        nint screen = GetDC(0), dc = CreateCompatibleDC(screen), bmp = CreateCompatibleBitmap(screen, w, h);
        nint old = SelectObject(dc, bmp);
        try
        {
            if (!PrintWindow(hwnd, dc, 2 /* PW_RENDERFULLCONTENT */)) return null;
            var full = Imaging.CreateBitmapSourceFromHBitmap(bmp, 0, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            double scale = Math.Min(1.0, maxWidth / (double)w);
            var small = new TransformedBitmap(full, new ScaleTransform(scale, scale));
            small.Freeze();
            return small;
        }
        catch (Exception e) when (e is COMException or ArgumentException) { return null; }
        finally { SelectObject(dc, old); DeleteObject(bmp); DeleteDC(dc); ReleaseDC(0, screen); }
    }

    [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left, Top, Right, Bottom; }
    delegate bool EnumProc(nint hwnd, nint param);
    [DllImport("user32")] static extern bool EnumWindows(EnumProc callback, nint param);
    [DllImport("user32")] static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32")] static extern bool IsIconic(nint hwnd);
    [DllImport("user32")] static extern nint GetWindow(nint hwnd, uint cmd);
    [DllImport("user32")] static extern nint GetWindowLongPtrW(nint hwnd, int index);
    [DllImport("user32")] static extern int GetWindowTextLengthW(nint hwnd);
    [DllImport("user32")] static extern bool GetWindowRect(nint hwnd, out Rect rect);
    [DllImport("user32")] static extern bool PrintWindow(nint hwnd, nint dc, uint flags);
    [DllImport("user32")] static extern nint GetDC(nint hwnd);
    [DllImport("user32")] static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("gdi32")] static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32")] static extern nint CreateCompatibleBitmap(nint dc, int w, int h);
    [DllImport("gdi32")] static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32")] static extern bool DeleteObject(nint obj);
    [DllImport("gdi32")] static extern bool DeleteDC(nint dc);
    [DllImport("dwmapi")] static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out int value, int size);
}
