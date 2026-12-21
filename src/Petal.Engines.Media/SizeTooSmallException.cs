namespace Petal.Engines.Media;

/// <summary>
/// A size asked for that the video can't be made as small as, even with the smallest picture at the lowest quality;
/// <see cref="SmallestBytes"/> is about the smallest it can be.
/// </summary>
public sealed class SizeTooSmallException(long smallestBytes, bool sound = false)
    : Exception($"This size is too small for this {(sound ? "sound" : "video")}. The smallest it can be is about {smallestBytes} bytes.")
{
    /// <summary>Whether the file is sound alone.</summary>
    public bool Sound { get; } = sound;

    public long SmallestBytes { get; } = smallestBytes;
}
