namespace SnapCraft.Models;

public readonly record struct RectI(int X, int Y, int Width, int Height)
{
    public int Left => X;
    public int Top => Y;
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;

    public bool Contains(int px, int py) => px >= Left && px < Right && py >= Top && py < Bottom;

    public RectI Intersect(RectI other)
    {
        int left = Math.Max(Left, other.Left);
        int top = Math.Max(Top, other.Top);
        int right = Math.Min(Right, other.Right);
        int bottom = Math.Min(Bottom, other.Bottom);
        return right > left && bottom > top
            ? new RectI(left, top, right - left, bottom - top)
            : new RectI(0, 0, 0, 0);
    }

    public static RectI FromLTRB(int left, int top, int right, int bottom)
    {
        int x = Math.Min(left, right);
        int y = Math.Min(top, bottom);
        return new RectI(x, y, Math.Abs(right - left), Math.Abs(bottom - top));
    }
}

public sealed record WindowCandidate(IntPtr Handle, string Title, RectI Bounds);

public sealed class HotkeyBinding
{
    public uint Modifiers { get; set; } // Win32 MOD_ALT=1, MOD_CONTROL=2, MOD_SHIFT=4, MOD_WIN=8
    public uint VirtualKey { get; set; }

    public HotkeyBinding() { }

    public HotkeyBinding(uint modifiers, uint virtualKey)
    {
        Modifiers = modifiers;
        VirtualKey = virtualKey;
    }

    public string DisplayText
    {
        get
        {
            if (VirtualKey == 0) return "未设置";
            var parts = new List<string>();
            if ((Modifiers & 0x0002) != 0) parts.Add("Ctrl");
            if ((Modifiers & 0x0001) != 0) parts.Add("Alt");
            if ((Modifiers & 0x0004) != 0) parts.Add("Shift");
            if ((Modifiers & 0x0008) != 0) parts.Add("Win");
            var key = System.Windows.Input.KeyInterop.KeyFromVirtualKey((int)VirtualKey);
            parts.Add(FormatKeyName(key));
            return string.Join(" + ", parts);
        }
    }

    private static string FormatKeyName(System.Windows.Input.Key key) => key switch
    {
        System.Windows.Input.Key.Snapshot => "PrintScreen",
        System.Windows.Input.Key.D0 => "0",
        System.Windows.Input.Key.D1 => "1",
        System.Windows.Input.Key.D2 => "2",
        System.Windows.Input.Key.D3 => "3",
        System.Windows.Input.Key.D4 => "4",
        System.Windows.Input.Key.D5 => "5",
        System.Windows.Input.Key.D6 => "6",
        System.Windows.Input.Key.D7 => "7",
        System.Windows.Input.Key.D8 => "8",
        System.Windows.Input.Key.D9 => "9",
        _ => key.ToString()
    };
}

public sealed class AppSettings
{
    // F1 (0x70)
    public HotkeyBinding RegionCaptureHotkey { get; set; } = new(0, 0x70);
    // Ctrl + Shift + S
    public HotkeyBinding ScrollingCaptureHotkey { get; set; } = new(0x0002 | 0x0004, 0x53);
    // Ctrl + Shift + F
    public HotkeyBinding FullscreenCaptureHotkey { get; set; } = new(0x0002 | 0x0004, 0x46);
    // F3 (0x72)
    public HotkeyBinding PinClipboardHotkey { get; set; } = new(0, 0x72);
    // Ctrl + Shift + O
    public HotkeyBinding OcrCaptureHotkey { get; set; } = new(0x0002 | 0x0004, 0x4F);
    // Ctrl + Shift + R
    public HotkeyBinding ScreenRecordHotkey { get; set; } = new(0x0002 | 0x0004, 0x52);

    public string DefaultSaveDirectory { get; set; } =
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "SnapCraft");
    public string FileNamePrefix { get; set; } = "SnapCraft";

    public string ImageFormat { get; set; } = "PNG"; // PNG or JPEG
    public int JpegQuality { get; set; } = 92;
    public bool LaunchOnStartup { get; set; } = false;
    public bool CopyToClipboardOnSave { get; set; } = true;
    public bool ShowNotifications { get; set; } = true;

    // Screen recording defaults
    public string DefaultVideoDirectory { get; set; } =
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "SnapCraft");
    public string RecordingFormat { get; set; } = "MP4"; // MP4 or GIF
    public int RecordingFps { get; set; } = 30; // 15, 30, 60
    public string RecordingQuality { get; set; } = "High"; // Standard, High, Ultra
    public bool RecordSystemAudio { get; set; } = true;
    public bool RecordMicrophone { get; set; } = false;
    public bool RecordCursor { get; set; } = true;
    public bool RecordingCountdown { get; set; } = true;

    // Appearance (Windows 11 Fluent Mica / Acrylic)
    public string ThemeMode { get; set; } = "System";       // System, Dark, Light
    public string BackdropStyle { get; set; } = "Mica";     // Mica, MicaAlt, Acrylic

    // AI Vision OCR & Document Conversion (BYOK, API key stored DPAPI-encrypted)
    public string AiProvider { get; set; } = "Gemini";      // Gemini, OpenAI, Qwen, GLM, Ollama, Custom
    public string AiBaseUrl { get; set; } = "https://generativelanguage.googleapis.com/v1beta";
    public string AiModel { get; set; } = "gemini-2.5-flash";
    public string AiApiKeyEncrypted { get; set; } = string.Empty;
}
