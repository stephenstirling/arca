using System.Buffers.Binary;
using System.Numerics;

namespace Arca.Core;

/// <summary>
/// BLAKE2sp, the other checksum RAR5 can store, written from RFC 7693 and the BLAKE2 paper: eight BLAKE2s hashes that
/// take turns at 64 bytes of the data each, and a ninth over their results.
/// </summary>
internal sealed class Blake2sp
{
    private const int Lanes = 8, Block = 64;

    private readonly Blake2s[] _leaves = new Blake2s[Lanes];
    private long _length;

    public Blake2sp()
    {
        for (uint i = 0; i < Lanes; i++) _leaves[i] = new Blake2s(offset: i, depth: 0, last: i == Lanes - 1);
    }

    public void Update(ReadOnlySpan<byte> data)
    {
        while (data.Length > 0)
        {
            int n = Math.Min(data.Length, Block - (int)(_length % Block));
            _leaves[_length / Block % Lanes].Update(data[..n]);
            _length += n;
            data = data[n..];
        }
    }

    public byte[] Finish()
    {
        var root = new Blake2s(offset: 0, depth: 1, last: true);
        foreach (var leaf in _leaves) root.Update(leaf.Finish());
        return root.Finish();
    }

    private sealed class Blake2s
    {
        private static readonly uint[] Iv =
            [0x6A09E667, 0xBB67AE85, 0x3C6EF372, 0xA54FF53A, 0x510E527F, 0x9B05688C, 0x1F83D9AB, 0x5BE0CD19];

        private static readonly byte[] Sigma =
        [
            0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15,
            14, 10, 4, 8, 9, 15, 13, 6, 1, 12, 0, 2, 11, 7, 5, 3,
            11, 8, 12, 0, 5, 2, 15, 13, 10, 14, 3, 6, 7, 1, 9, 4,
            7, 9, 3, 1, 13, 12, 11, 14, 2, 6, 5, 10, 4, 0, 15, 8,
            9, 0, 5, 7, 2, 4, 10, 15, 14, 1, 11, 12, 6, 8, 3, 13,
            2, 12, 6, 10, 0, 11, 8, 3, 4, 13, 7, 5, 15, 14, 1, 9,
            12, 5, 1, 15, 14, 13, 4, 10, 0, 7, 6, 3, 9, 2, 8, 11,
            13, 11, 7, 14, 12, 1, 3, 9, 5, 0, 15, 4, 8, 6, 2, 10,
            6, 15, 14, 9, 11, 3, 0, 8, 12, 2, 13, 7, 1, 4, 10, 5,
            10, 2, 8, 4, 7, 6, 1, 5, 15, 11, 9, 14, 3, 12, 13, 0,
        ];

        private readonly uint[] _h = (uint[])Iv.Clone();
        private readonly byte[] _pending = new byte[Block];
        private readonly bool _last;
        private int _held;
        private ulong _count;

        public Blake2s(uint offset, uint depth, bool last)
        {
            _last = last;
            _h[0] ^= 32 | (Lanes << 16) | (2u << 24);   // 32-byte result, no key, 8 branches, 2 levels
            _h[2] ^= offset;
            _h[3] ^= (depth << 16) | (32u << 24);       // the level, and 32-byte results below the top
        }

        public void Update(ReadOnlySpan<byte> data)
        {
            while (data.Length > 0)
            {
                // The final block is treated differently, so a full one waits until there is more.
                if (_held == Block)
                {
                    _count += Block;
                    Compress(final: false);
                    _held = 0;
                }
                int n = Math.Min(data.Length, Block - _held);
                data[..n].CopyTo(_pending.AsSpan(_held));
                _held += n;
                data = data[n..];
            }
        }

        public byte[] Finish()
        {
            _pending.AsSpan(_held).Clear();
            _count += (uint)_held;
            Compress(final: true);
            var result = new byte[32];
            for (int i = 0; i < 8; i++) BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(i * 4), _h[i]);
            return result;
        }

        private void Compress(bool final)
        {
            Span<uint> m = stackalloc uint[16];
            Span<uint> v = stackalloc uint[16];
            for (int i = 0; i < 16; i++) m[i] = BinaryPrimitives.ReadUInt32LittleEndian(_pending.AsSpan(i * 4));
            _h.CopyTo(v);
            Iv.CopyTo(v[8..]);
            v[12] ^= (uint)_count;
            v[13] ^= (uint)(_count >> 32);
            if (final) v[14] = ~v[14];
            if (final && _last) v[15] = ~v[15];

            for (int round = 0; round < 10; round++)
            {
                var s = Sigma.AsSpan(round * 16, 16);
                Mix(ref v[0], ref v[4], ref v[8], ref v[12], m[s[0]], m[s[1]]);
                Mix(ref v[1], ref v[5], ref v[9], ref v[13], m[s[2]], m[s[3]]);
                Mix(ref v[2], ref v[6], ref v[10], ref v[14], m[s[4]], m[s[5]]);
                Mix(ref v[3], ref v[7], ref v[11], ref v[15], m[s[6]], m[s[7]]);
                Mix(ref v[0], ref v[5], ref v[10], ref v[15], m[s[8]], m[s[9]]);
                Mix(ref v[1], ref v[6], ref v[11], ref v[12], m[s[10]], m[s[11]]);
                Mix(ref v[2], ref v[7], ref v[8], ref v[13], m[s[12]], m[s[13]]);
                Mix(ref v[3], ref v[4], ref v[9], ref v[14], m[s[14]], m[s[15]]);
            }
            for (int i = 0; i < 8; i++) _h[i] ^= v[i] ^ v[i + 8];
        }

        private static void Mix(ref uint a, ref uint b, ref uint c, ref uint d, uint x, uint y)
        {
            a += b + x;
            d = BitOperations.RotateRight(d ^ a, 16);
            c += d;
            b = BitOperations.RotateRight(b ^ c, 12);
            a += b + y;
            d = BitOperations.RotateRight(d ^ a, 8);
            c += d;
            b = BitOperations.RotateRight(b ^ c, 7);
        }
    }
}
