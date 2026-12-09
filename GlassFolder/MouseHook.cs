using System.Runtime.InteropServices;
using GlassFolder.Interop;
using GlassFolder.Services;

namespace GlassFolder;

/// <summary>
/// 全局鼠标抬起监听（WH_MOUSE_LL）。只在「有面板展开」或「有菜单打开」时安装，
/// 用于实现「点击空白处收起」，不拦截、不吞掉任何鼠标事件。
/// </summary>
public sealed class MouseHook : IDisposable
{
    private const int WH_MOUSE_LL = 14;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_MBUTTONUP = 0x0208;

    private IntPtr _hook;
    private NativeMethods.LowLevelMouseProc? _proc;

    /// <summary>
    /// 鼠标按键抬起。x, y 为屏幕物理像素。
    /// 监听「抬起」而不是「按下」：用户从桌面开始拖拽图标时，按下发生在文件夹之外，
    /// 若在按下时就收起面板，展开状态下拖入就不可用了。
    /// </summary>
    public event Action<int, int>? MouseUp;

    public bool IsInstalled => _hook != IntPtr.Zero;

    public void Install()
    {
        if (_hook != IntPtr.Zero) return;
        _proc = HookProc;
        _hook = NativeMethods.SetWindowsHookEx(WH_MOUSE_LL, _proc, NativeMethods.GetModuleHandle(null), 0);
        if (_hook == IntPtr.Zero)
            Log.Warn($"鼠标钩子安装失败：{Marshal.GetLastWin32Error()}");
    }

    public void Uninstall()
    {
        if (_hook == IntPtr.Zero) return;
        NativeMethods.UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
        _proc = null;
    }

    private IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var msg = wParam.ToInt32();
            if (msg is WM_LBUTTONUP or WM_RBUTTONUP or WM_MBUTTONUP)
            {
                try
                {
                    var data = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                    MouseUp?.Invoke(data.pt.X, data.pt.Y);
                }
                catch (Exception ex)
                {
                    Log.Error("鼠标钩子回调异常", ex);
                }
            }
        }

        return NativeMethods.CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    public void Dispose() => Uninstall();
}
