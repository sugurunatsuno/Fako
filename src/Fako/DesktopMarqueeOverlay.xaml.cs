using System.Windows;
using System.Windows.Interop;
using static Fako.Interop.NativeMethods;

namespace Fako;

/// <summary>
/// デスクトップ上でのドラッグ範囲選択時に表示するクリック透過の半透明矩形オーバーレイ。
/// 物理ピクセル座標で SetWindowPos するため、マルチモニター・混在 DPI でも位置ずれしない。
/// </summary>
public partial class DesktopMarqueeOverlay : Window
{
    private IntPtr _hwnd;

    public DesktopMarqueeOverlay()
    {
        InitializeComponent();
        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            var ex = GetWindowLongPtr(_hwnd, GWL_EXSTYLE).ToInt64();
            ex |= WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE;
            SetWindowLongPtr(_hwnd, GWL_EXSTYLE, new IntPtr(ex));
        };
    }

    public void ShowAtPhysicalRect(int x, int y, int width, int height)
    {
        if (width < 2 || height < 2)
        {
            HideOverlay();
            return;
        }
        if (!IsVisible) Show();
        if (_hwnd != IntPtr.Zero)
        {
            SetWindowPos(_hwnd, HWND_TOPMOST, x, y, width, height, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        }
    }

    public void HideOverlay()
    {
        if (IsVisible) Hide();
    }
}
