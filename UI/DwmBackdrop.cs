using SnapVault.Native;

namespace SnapVault.UI;

internal static unsafe class DwmBackdrop
{
    // Subtle slate border in Win32 COLORREF (0x00BBGGRR)
    private const uint DefaultBorderColorBgr = 0x004A3B33;

    internal static bool EnableAcrylic(nint hwnd, bool darkMode = true, bool roundedCorners = true)
    {
        if (hwnd == 0) return false;

        int dark = darkMode ? 1 : 0;
        Win32.DwmSetWindowAttribute(hwnd, Win32.DWMWA_USE_IMMERSIVE_DARK_MODE, &dark, sizeof(int));

        if (roundedCorners)
        {
            int round = Win32.DWMWCP_ROUND;
            Win32.DwmSetWindowAttribute(hwnd, Win32.DWMWA_WINDOW_CORNER_PREFERENCE, &round, sizeof(int));
        }

        uint borderColor = DefaultBorderColorBgr;
        Win32.DwmSetWindowAttribute(hwnd, Win32.DWMWA_BORDER_COLOR, &borderColor, sizeof(uint));

        var margins = new Win32.MARGINS
        {
            cxLeftWidth = -1,
            cxRightWidth = -1,
            cyTopHeight = -1,
            cyBottomHeight = -1
        };
        Win32.DwmExtendFrameIntoClientArea(hwnd, ref margins);

        int backdropType = Win32.DWMSBT_TRANSIENTWINDOW;
        int hr = Win32.DwmSetWindowAttribute(hwnd, Win32.DWMWA_SYSTEMBACKDROP_TYPE, &backdropType, sizeof(int));
        return hr == 0;
    }

    internal static void SetWindowOpacity(nint hwnd, byte alpha, bool restoreAcrylicWhenOpaque = false)
    {
        if (hwnd == 0) return;

        nint exStyle = Win32.GetWindowLongPtrW(hwnd, Win32.GWL_EXSTYLE);
        bool isLayered = (exStyle & (nint)Win32.WS_EX_LAYERED) != 0;

        if (alpha >= 254)
        {
            if (isLayered)
            {
                Win32.SetWindowLongPtrW(hwnd, Win32.GWL_EXSTYLE, exStyle & ~(nint)Win32.WS_EX_LAYERED);
                Win32.SetWindowPos(
                    hwnd,
                    0,
                    0,
                    0,
                    0,
                    0,
                    Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | 0x0020);

                if (restoreAcrylicWhenOpaque)
                {
                    EnableAcrylic(hwnd);
                }

                Win32.InvalidateRect(hwnd, null, false);
            }
            return;
        }

        if (!isLayered)
        {
            Win32.SetWindowLongPtrW(hwnd, Win32.GWL_EXSTYLE, exStyle | (nint)Win32.WS_EX_LAYERED);
        }

        Win32.SetLayeredWindowAttributes(hwnd, 0, alpha, Win32.LWA_ALPHA);
    }

    internal static void SetWindowOpacityPercent(nint hwnd, float opacity01, bool restoreAcrylicWhenOpaque = false)
    {
        float clamped = Math.Clamp(opacity01, 0.05f, 1.0f);
        byte alpha = clamped >= 0.995f
            ? (byte)255
            : (byte)Math.Clamp((int)MathF.Round(clamped * 255f), 1, 253);
        SetWindowOpacity(hwnd, alpha, restoreAcrylicWhenOpaque);
    }
}
