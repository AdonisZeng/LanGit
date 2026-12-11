using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace LanGit.Ui.Theming;

/// <summary>
/// 系统标题栏跟随主题。Windows 10 1903+ 与 Windows 11 支持 DWM 深色模式；
/// 不支持时保持系统默认，不影响内容区配色。
/// </summary>
public static class TitleBarTheme
{
    private const int DwmwaUseImmersiveDarkMode = 20;

    /// <summary>把窗口标题栏设为与当前主题一致。</summary>
    public static void Apply(Window window)
    {
        try
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero)
            {
                return;
            }

            var value = ThemeManager.Current == AppTheme.Dark ? 1 : 0;
            DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkMode, ref value, sizeof(int));
        }
        catch
        {
            // 老系统没有该属性；忽略即可。
        }
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(
        IntPtr window,
        int attribute,
        ref int value,
        int size);
}
