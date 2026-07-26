using System.Text;
using MailKit;

namespace LlamaMail.Services;

/// <summary>
/// Connects MailKit's byte-level protocol logger to the in-app developer log.
/// MailKit performs authentication-aware redaction before bytes reach this stream.
/// </summary>
internal static class MailProtocolLogging
{
    public static ProtocolLogger Create(
        DebugLogService logs,
        string source,
        string scope)
    {
        var stream = new DebugProtocolLogStream(logs, source, scope);
        return new ProtocolLogger(stream, leaveOpen: false)
        {
            RedactSecrets = true,
            LogTimestamps = false,
            ClientPrefix = "CLIENT ",
            ServerPrefix = "SERVER "
        };
    }

    private sealed class DebugProtocolLogStream(
        DebugLogService logs,
        string source,
        string scope) : Stream
    {
        private const int MaximumLineLength = 16000;
        private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
        private readonly StringBuilder _line = new();
        private readonly object _gate = new();
        private bool _disposed;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => !_disposed;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (count == 0)
                return;

            lock (_gate)
            {
                var characterCount = _decoder.GetCharCount(
                    buffer,
                    offset,
                    count,
                    flush: false);
                var characters = new char[characterCount];
                _decoder.GetChars(
                    buffer,
                    offset,
                    count,
                    characters,
                    0,
                    flush: false);
                Append(characters);
            }
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (buffer.IsEmpty)
                return;

            lock (_gate)
            {
                var characterCount = _decoder.GetCharCount(buffer, flush: false);
                Span<char> characters = characterCount <= 2048
                    ? stackalloc char[characterCount]
                    : new char[characterCount];
                _decoder.GetChars(buffer, characters, flush: false);
                Append(characters);
            }
        }

        private void Append(ReadOnlySpan<char> characters)
        {
            foreach (var character in characters)
            {
                if (character == '\r')
                    continue;
                if (character == '\n')
                {
                    Emit();
                    continue;
                }

                _line.Append(character);
                if (_line.Length >= MaximumLineLength)
                    Emit(" … [continued]");
            }
        }

        private void Emit(string suffix = "")
        {
            if (_line.Length == 0)
                return;
            logs.Write(source, "trace", scope, _line + suffix);
            _line.Clear();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_disposed)
            {
                lock (_gate)
                {
                    Span<char> finalCharacters = stackalloc char[8];
                    var count = _decoder.GetChars(
                        ReadOnlySpan<byte>.Empty,
                        finalCharacters,
                        flush: true);
                    Append(finalCharacters[..count]);
                    Emit();
                    _disposed = true;
                }
            }
            base.Dispose(disposing);
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) =>
            throw new NotSupportedException();
    }
}
