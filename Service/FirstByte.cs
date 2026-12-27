using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace UdpPortWatch;

// Each probe asks for a fresh HTTP/1.1 connection. Time only the first nonempty
// decrypted read from that HTTPS response. No request or response bytes are kept.
internal sealed class FirstByte
{
    private static readonly HttpRequestOptionsKey<FirstByte> Key = new("UdpPortWatch.Timing");
    private readonly long start = Stopwatch.GetTimestamp();
    public int Milliseconds { get; private set; }

    public FirstByte(HttpRequestMessage request) => request.Options.Set(Key, this);

    public static ValueTask<Stream> Filter(SocketsHttpPlaintextStreamFilterContext context, CancellationToken token)
    {
        Stream stream = context.PlaintextStream;
        if (context.InitialRequestMessage.RequestUri?.Scheme == Uri.UriSchemeHttps &&
            context.InitialRequestMessage.Options.TryGetValue(Key, out var timing))
            stream = new TimedStream(stream, timing);
        return ValueTask.FromResult(stream);
    }

    internal sealed class TimedStream(Stream inner, FirstByte timing) : Stream
    {
        private int Received(int length)
        {
            if (length > 0 && timing.Milliseconds == 0)
                timing.Milliseconds = Math.Max(1, (int)Stopwatch.GetElapsedTime(timing.start).TotalMilliseconds);
            return length;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
            Received(await inner.ReadAsync(buffer, token).ConfigureAwait(false));
        public override int Read(byte[] buffer, int offset, int count) => Received(inner.Read(buffer, offset, count));
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            ReadAsync(buffer.AsMemory(offset, count), token).AsTask();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default) =>
            inner.WriteAsync(buffer, token);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            inner.WriteAsync(buffer, offset, count, token);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override bool CanRead => inner.CanRead;
        public override bool CanWrite => inner.CanWrite;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken token) => inner.FlushAsync(token);
        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
