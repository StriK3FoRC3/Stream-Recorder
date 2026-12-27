namespace StreamRecorder.App.Services;

/// <summary>A page that needs more than one screenshot (for example a long scrolling page).</summary>
public interface IShotPage
{
    int ShotCount { get; }

    /// <summary>Brings part <paramref name="index"/> (0-based) into view.</summary>
    void ShowShot(int index);
}
