namespace RitsukageGif.Core
{
    public sealed record RawFrame(byte[] Pixels, int DelayMs)
    {
        internal Action<byte[]>? ReturnBuffer { get; init; }

        internal void Release()
        {
            ReturnBuffer?.Invoke(Pixels);
        }
    }
}
