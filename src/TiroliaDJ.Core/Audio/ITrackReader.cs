using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("TiroliaDJ.Tests")]
[assembly: InternalsVisibleTo("SkinShots")]
[assembly: InternalsVisibleTo("TiroliaDJ.UiTests")]

namespace TiroliaDJ.Core.Audio;

/// <summary>Source of decoded 44.1 kHz stereo float samples for a deck (abstracted so failures can be tested).</summary>
public interface ITrackReader : IDisposable
{
    double DurationSeconds { get; }
    double PositionSeconds { get; }
    int Read(float[] buffer, int offset, int count);
    void Seek(double seconds);
}
