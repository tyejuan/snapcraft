using System.Windows.Interop;
using SnapCraft.Models;
using SnapCraft.Native;

namespace SnapCraft.Services;

public enum HotkeyAction
{
    RegionCapture = 1,
    ScrollingCapture = 2,
    FullscreenCapture = 3,
    PinClipboard = 4,
    OcrCapture = 5,
    ScreenRecord = 6
}

public sealed class HotkeyService : IDisposable
{
    private readonly HwndSource _hwndSource;
    private readonly HashSet<int> _registeredIds = [];
    private bool _disposed;

    public event Action<HotkeyAction>? HotkeyPressed;

    public HotkeyService()
    {
        var parameters = new HwndSourceParameters("SnapCraftHotkeySink")
        {
            Width = 0,
            Height = 0,
            PositionX = 0,
            PositionY = 0,
            WindowStyle = 0
        };
        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);
    }

    public List<string> ApplyBindings(AppSettings settings)
    {
        UnregisterAll();
        var failed = new List<string>();

        TryRegister(HotkeyAction.RegionCapture, settings.RegionCaptureHotkey, "区域/窗口截图", failed);
        TryRegister(HotkeyAction.ScrollingCapture, settings.ScrollingCaptureHotkey, "手动滚动长截图", failed);
        TryRegister(HotkeyAction.FullscreenCapture, settings.FullscreenCaptureHotkey, "全屏截图", failed);
        TryRegister(HotkeyAction.PinClipboard, settings.PinClipboardHotkey, "剪贴板贴图", failed);
        TryRegister(HotkeyAction.OcrCapture, settings.OcrCaptureHotkey, "OCR 截图识别", failed);
        TryRegister(HotkeyAction.ScreenRecord, settings.ScreenRecordHotkey, "屏幕录制", failed);

        return failed;
    }

    private void TryRegister(HotkeyAction action, HotkeyBinding? binding, string label, List<string> failed)
    {
        if (binding is null || binding.VirtualKey == 0) return;
        int id = (int)action;
        bool ok = Win32.RegisterHotKey(
            _hwndSource.Handle,
            id,
            binding.Modifiers | Win32.MOD_NOREPEAT,
            binding.VirtualKey);

        if (ok)
        {
            _registeredIds.Add(id);
        }
        else
        {
            failed.Add($"{label} ({binding.DisplayText})");
        }
    }

    public void UnregisterAll()
    {
        foreach (int id in _registeredIds)
        {
            Win32.UnregisterHotKey(_hwndSource.Handle, id);
        }
        _registeredIds.Clear();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32.WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (Enum.IsDefined(typeof(HotkeyAction), id))
            {
                handled = true;
                HotkeyPressed?.Invoke((HotkeyAction)id);
            }
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        UnregisterAll();
        _hwndSource.RemoveHook(WndProc);
        _hwndSource.Dispose();
    }
}
