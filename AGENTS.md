# AGENTS.md — SnapCraft Developer & Agent Guide

## 1. Project Overview
**SnapCraft** is a lightweight, native Windows system-level screenshot and screen recording utility built with **.NET 8 (`net8.0-windows10.0.19041.0`) + WPF + WinForms + Win32 / DWM / WinRT / Media Foundation / WASAPI**.

- **Zero external NuGet / binary dependencies**: All screen capture, scrolling stitch, OCR, MP4 H.264/AAC encoding, GIF89a encoding, and WASAPI audio mixing are implemented directly against Windows APIs and pure C#.
- **Target platform**: Windows 10 2004+ / Windows 11 (`x64`), Per-Monitor V2 DPI aware (`app.manifest`).

## 2. Repository Structure
```text
App.xaml / App.xaml.cs          # App entry, Local\ single-instance mutex, tray/hotkey orchestration, OnExit cleanup
app.manifest                    # PerMonitorV2 DPI awareness & longPathAware
SnapCraft.csproj                # .NET 8 WinExe (WPF + WinForms + AllowUnsafeBlocks)
Native/
  Win32.cs                      # P/Invoke declarations (GDI, DWM, Hotkeys, Clipboard, Cursor, DPI)
Models/
  AppSettings.cs                # User preferences, HotkeyBinding, RectI, WindowCandidate
  AnnotationItem.cs             # Annotation models (Rect, Ellipse, Arrow, Brush, Highlighter, Mosaic, Blur, Number, Text)
  RecordingOptions.cs           # Screen recording configuration & bitrate calculation
Services/
  ScreenCaptureService.cs       # Multi-monitor BitBlt capture, DWM window enumeration, BitmapSource conversion
  ImageExportService.cs         # Pure Win32 clipboard export, Save/QuickSave, annotation & blur/mosaic rendering
  LongScreenshotStitcher.cs     # Incremental overlap-matching stitcher with sticky header/footer & scrollbar filtering
  OcrService.cs                 # Offline Windows.Media.Ocr.OcrEngine wrapper with CJK spacing cleanup
  CaptureHistoryService.cs      # Compact in-memory PNG ring buffer (last 12 captures)
  HotkeyService.cs              # Hidden HwndSource global hotkey dispatcher
  SettingsService.cs            # %AppData%\SnapCraft\settings.json persistence & HKCU Run startup toggle
  TrayIconService.cs            # Dark Fluent system tray icon & dynamic context menu
  SelfVerifier.cs               # Automated headless/UI self-test runner (--self-test <reportPath>)
  ThemeService.cs               # Win11 DWM Mica/MicaAlt/Acrylic backdrop, Light/Dark system sync, DPAPI secret crypto
  Ai/
    AiVisionModels.cs           # Structured schemas for Excel table, editable PPT slide, Word doc
    AiVisionService.cs          # Zero-NuGet Gemini native + OpenAI-compatible (Qwen/GLM/OpenAI/Ollama) client
    OfficeDocumentExporter.cs   # Pure ZipArchive OpenXML (.xlsx/.pptx/.docx) + Win32 CF_HTML table clipboard
  Recording/
    ScreenRecordingSession.cs   # Zero-GC CreateDIBSection capture loop + MTA COM lifecycle + cursor overlay
    MediaFoundationMp4Writer.cs # IMFSinkWriter H.264 + AAC hardware-preferred MP4 encoder
    GifWriter.cs                # Pure C# GIF89a LZW animated encoder
    WasapiAudioMixer.cs         # WASAPI system loopback + microphone real-time 48kHz stereo PCM mixer
Views/
  TrayFlyoutWindow.xaml(.cs)    # Win11 Fluent Mica tray home panel (6 tiles, recent thumbnails, pin status)
  CaptureOverlayWindow.xaml(.cs)# Frozen virtual-desktop overlay, magnifier/color picker, layered annotation canvases
  ScrollingFrameWindow.xaml(.cs)# Click-through, WDA_EXCLUDEFROMCAPTURE scrolling capture border
  ScrollingControlWindow.xaml(.cs)# Live scrolling preview & export dock
  RecordingFrameWindow.xaml(.cs)# Click-through, WDA_EXCLUDEFROMCAPTURE red recording border + 3-2-1 countdown
  RecordingControlBar.xaml(.cs) # Pre-recording config bar & active recording HUD (timer, audio meter, pause/stop)
  PinWindow.xaml(.cs)           # Always-on-top floating image pin (zoom, opacity, 90° rotate, click-through)
  OcrResultWindow.xaml(.cs)     # Offline OCR result viewer with source preview, merge-lines, TXT export
  SettingsWindow.xaml(.cs)      # Hotkeys, image export, and recording defaults UI
  ToastNotificationWindow.xaml(.cs)# Non-activating dark toast card with thumbnail & click-to-locate
Themes/
  DarkTheme.xaml                # Win11 Fluent dark color palette & control styles
  LightTheme.xaml               # Win11 Fluent light color palette & control styles
  Icons.xaml                    # Crisp 24x24 vector icon geometries
installer/
  SnapCraft.iss                 # Inno Setup 6 per-user installer script
build-release.ps1               # One-click build + self-test + Portable EXE + Inno Setup installer script
```

## 3. Build, Test & Publish Commands

### Build (Release)
```powershell
dotnet build SnapCraft.csproj -c Release
# In offline/sandboxed environments where project.assets.json is already restored:
dotnet build SnapCraft.csproj -c Release --no-restore
```

### Run Automated Self-Verification Suite
Always run `--self-test` after modifying capture, stitching, annotations, OCR, XAML views, or recording code:
```powershell
.\bin\Release\net8.0-windows10.0.19041.0\SnapCraft.exe --self-test selftest.txt
Get-Content selftest.txt
```
Exit code `0` means all checks passed (long screenshot stitching, all annotation types, Windows OCR, window enumeration, all 8 WPF XAML views, GIF89a encoder, Media Foundation H.264 MP4 encoder, and STA→MTA `ScreenRecordingSession`).

### Single-File Publish
```powershell
dotnet publish SnapCraft.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
```

## 4. Critical Engineering Invariants (Do Not Regress)
1. **Pure Win32 Clipboard Only (`ImageExportService`)**:
   - Always write clipboard data via Win32 `OpenClipboard(IntPtr.Zero)` → `EmptyClipboard()` → `SetClipboardData(CF_DIB + PNG / CF_UNICODETEXT)` → `finally CloseClipboard()`.
   - **Never** revert to WPF `System.Windows.Clipboard.SetDataObject(..., true)` — OLE delayed rendering deadlocks/desyncs Windows Remote Desktop (`rdpclip.exe`), leaving the remote clipboard stuck on old screenshots.
   - Always inspect the boolean return value of clipboard helpers and inform the user on contention.
2. **Strict MTA Apartment for Recording COM Objects**:
   - `MediaFoundationMp4Writer` (`IMFSinkWriter`) and `WasapiAudioMixer` (`IMMDeviceEnumerator`/`IAudioClient`) **must** be created, written to, finalized, and disposed on **MTA** threads (`ApartmentState.MTA`).
   - Creating `IMFSinkWriter` on WPF's STA UI thread and calling it from a background MTA thread triggers `0x80004002 (E_NOINTERFACE)`.
3. **No Global `Enter` / `Esc` Hotkey Hijacking**:
   - Never call `Win32.RegisterHotKey` with bare `VK_RETURN` or `VK_ESCAPE` during scrolling capture or recording; it breaks input in all other desktop applications.
4. **GDI+ `Bitmap` Thread Safety & Resource Lifecycle**:
   - `System.Drawing.Bitmap` is not thread-safe. Always clone before handing off to async tasks (see `OcrResultWindow`), guard UI updates against window closure, and dispose GDI handles/fonts (`TrayIconService._menuFont`, `DeleteObject`, `DeleteDC`, `ReleaseDC`).
   - Always use `Local\` for the single-instance mutex and perform full cleanup in `App.OnExit`.
5. **High-DPI & Capture Exclusion**:
   - Any floating HUD/border visible during scrolling capture or screen recording (`ScrollingFrameWindow`, `ScrollingControlWindow`, `RecordingFrameWindow`, `RecordingControlBar`) must call `Win32.SetWindowDisplayAffinity(hwnd, Win32.WDA_EXCLUDEFROMCAPTURE)` and scale physical border padding by monitor DPI.
   - In `CaptureOverlayWindow`, keep `DipToPhysical` (`0..W-1` for pixel sampling) separate from `DipToPhysicalEdge` (`0..W` for selection bounds) so edge drags don't lose 1px.
   - Keep committed annotations (`AnnotationCanvas`) separate from the active drag preview (`ActiveAnnotationCanvas`) to avoid O(N) rebuilds on every `MouseMove`.
