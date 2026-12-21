namespace RitsukageGif.Core
{
    public sealed class GifTiming(int fps = 50)
    {
        // Some GIF players stretch 10 ms frames to 100 ms. Use a 20 ms grid at high capture rates.
        private readonly int _step = fps >= 50 ? 2 : 1;
        private long _centiseconds;
        private long _milliseconds;

        public int Next(int milliseconds)
        {
            _milliseconds += Math.Max(1, milliseconds);
            // Round absolute timestamps only once so fractional frame periods do not accumulate error.
            var target = (_milliseconds + 5 * _step) / (10 * _step) * _step;
            if (_centiseconds == 0) target = Math.Max(2, target);
            var result = target - _centiseconds;
            if (result < 2) return 0;
            _centiseconds = target;
            return checked((int)result);
        }
    }
}
