#nullable enable
using System;
using System.Buffers;
using System.Text;

namespace UnityWry
{
    // Only used when the caller already has UTF-16 text.
    internal readonly ref struct Utf8Buffer
    {
        private readonly byte[]? _rented;
        public ReadOnlySpan<byte> Bytes { get; }

        public Utf8Buffer(string text, Span<byte> scratch)
        {
            if (text == null) throw new ArgumentNullException(nameof(text));
            // One UTF-16 code unit needs at most three UTF-8 bytes.
            int length = text.Length <= scratch.Length / 3 ? 0 : Encoding.UTF8.GetByteCount(text);
            _rented = length > scratch.Length ? ArrayPool<byte>.Shared.Rent(length) : null;
            Span<byte> buffer = _rented == null ? scratch : _rented;
            Bytes = buffer.Slice(0, Encoding.UTF8.GetBytes(text.AsSpan(), buffer));
        }

        public void Dispose()
        {
            if (_rented != null) ArrayPool<byte>.Shared.Return(_rented);
        }
    }
}
