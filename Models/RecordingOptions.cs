namespace SnapCraft.Models;

public enum RecordingFormat
{
    Mp4,
    Gif
}

public enum RecordingQuality
{
    Standard,
    High,
    Ultra
}

public sealed class RecordingOptions
{
    public RectI CaptureRect { get; set; }
    public RecordingFormat Format { get; set; } = RecordingFormat.Mp4;
    public int Fps { get; set; } = 30;
    public RecordingQuality Quality { get; set; } = RecordingQuality.High;
    public bool CaptureSystemAudio { get; set; } = true;
    public bool CaptureMicrophone { get; set; } = false;
    public bool CaptureCursor { get; set; } = true;
    public string OutputPath { get; set; } = string.Empty;

    public int ComputeTargetBitrateBps(int width, int height)
    {
        double pixels = (double)width * height;
        double baseBps = pixels * Math.Clamp(Fps, 10, 60) * Quality switch
        {
            RecordingQuality.Standard => 0.08,
            RecordingQuality.Ultra => 0.22,
            _ => 0.14
        };
        return (int)Math.Clamp(baseBps, 1_200_000, 28_000_000);
    }
}
