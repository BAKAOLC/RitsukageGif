namespace RitsukageGif.Core
{
    public interface IReusableFrameSource : IFrameSource
    {
        // The caller owns each returned buffer until it passes it back for another capture.
        byte[] Capture(byte[]? destination, CancellationToken token);
    }
}
