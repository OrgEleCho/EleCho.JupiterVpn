// EleCho.JupiterVpn.SslVpn.Core - 高性能二进制操作工具
// 使用 Span<T> 和 Range 运算符

using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace EleCho.JupiterVpn.SslVpn;

/// <summary>
/// 高性能二进制操作工具类
/// </summary>
public static class BinaryHelper
{
    /// <summary>读取大端序 ushort</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ushort ReadUInt16BigEndian(ReadOnlySpan<byte> source) =>
        BinaryPrimitives.ReadUInt16BigEndian(source);

    /// <summary>读取大端序 uint</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint ReadUInt32BigEndian(ReadOnlySpan<byte> source) =>
        BinaryPrimitives.ReadUInt32BigEndian(source);

    /// <summary>写入大端序 ushort</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void WriteUInt16BigEndian(Span<byte> destination, ushort value) =>
        BinaryPrimitives.WriteUInt16BigEndian(destination, value);

    /// <summary>写入大端序 uint</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void WriteUInt32BigEndian(Span<byte> destination, uint value) =>
        BinaryPrimitives.WriteUInt32BigEndian(destination, value);

    /// <summary>检查魔术字节</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool HasMagic(ReadOnlySpan<byte> data) =>
        data.Length >= 8 && data[..8].SequenceEqual(VpnProtocol.Magic);

    /// <summary>写入魔术字节</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void WriteMagic(Span<byte> destination) =>
        VpnProtocol.Magic.CopyTo(destination);

    /// <summary>递增大端序计数器</summary>
    public static void IncrementBigEndian(Span<byte> counter)
    {
        for (int i = counter.Length - 1; i >= 0; i--)
        {
            if (++counter[i] != 0) break;
        }
    }

    /// <summary>从池中租借缓冲区</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte[] Rent(int minimumLength) =>
        ArrayPool<byte>.Shared.Rent(minimumLength);

    /// <summary>归还缓冲区到池</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Return(byte[] array, bool clearArray = false) =>
        ArrayPool<byte>.Shared.Return(array, clearArray);
}

/// <summary>
/// 可复用的缓冲区写入器
/// </summary>
public ref struct SpanWriter
{
    private readonly Span<byte> _buffer;
    private int _position;

    public SpanWriter(Span<byte> buffer)
    {
        _buffer = buffer;
        _position = 0;
    }

    public readonly int Position => _position;
    public readonly int Remaining => _buffer.Length - _position;
    public readonly Span<byte> Written => _buffer[.._position];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteByte(byte value) => _buffer[_position++] = value;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteUInt16BE(ushort value)
    {
        BinaryPrimitives.WriteUInt16BigEndian(_buffer[_position..], value);
        _position += 2;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteUInt32BE(uint value)
    {
        BinaryPrimitives.WriteUInt32BigEndian(_buffer[_position..], value);
        _position += 4;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteBytes(ReadOnlySpan<byte> data)
    {
        data.CopyTo(_buffer[_position..]);
        _position += data.Length;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteMagic()
    {
        VpnProtocol.Magic.CopyTo(_buffer[_position..]);
        _position += 8;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Advance(int count) => _position += count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<byte> GetSpan(int length) => _buffer.Slice(_position, length);
}

/// <summary>
/// 可复用的缓冲区读取器
/// </summary>
public ref struct SpanReader
{
    private readonly ReadOnlySpan<byte> _buffer;
    private int _position;

    public SpanReader(ReadOnlySpan<byte> buffer)
    {
        _buffer = buffer;
        _position = 0;
    }

    public readonly int Position => _position;
    public readonly int Remaining => _buffer.Length - _position;
    public readonly bool HasData => _position < _buffer.Length;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte ReadByte() => _buffer[_position++];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort ReadUInt16BE()
    {
        var value = BinaryPrimitives.ReadUInt16BigEndian(_buffer[_position..]);
        _position += 2;
        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint ReadUInt32BE()
    {
        var value = BinaryPrimitives.ReadUInt32BigEndian(_buffer[_position..]);
        _position += 4;
        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<byte> ReadBytes(int count)
    {
        var span = _buffer.Slice(_position, count);
        _position += count;
        return span;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryReadMagic()
    {
        if (_buffer.Length < _position + 8) return false;
        var result = _buffer.Slice(_position, 8).SequenceEqual(VpnProtocol.Magic);
        if (result) _position += 8;
        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Skip(int count) => _position += count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<byte> Slice(int length) => _buffer.Slice(_position, length);
}
