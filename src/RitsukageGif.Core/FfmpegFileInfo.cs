namespace RitsukageGif.Core
{
    public sealed class FfmpegFileInfo
    {
        internal FfmpegFileInfo(string executable, string path, int width, int height, double frameDuration,
            double startTime, double seekBase, double duration, FfmpegFrameColor color,
            IReadOnlyList<(int StreamIndex, VideoAudioTrackKind Kind)> audioTracks)
        {
            Executable = executable;
            Path = path;
            Width = width;
            Height = height;
            FrameDuration = frameDuration;
            StartTime = startTime;
            SeekBase = seekBase;
            Duration = duration;
            Color = color;
            AudioTracks = audioTracks;
        }

        internal string Executable { get; }
        internal string Path { get; }
        public int Width { get; }
        public int Height { get; }
        public double FrameDuration { get; }
        internal double StartTime { get; }
        internal double SeekBase { get; }
        public double Duration { get; }
        internal FfmpegFrameColor Color { get; }
        public IReadOnlyList<(int StreamIndex, VideoAudioTrackKind Kind)> AudioTracks { get; }
    }
}
