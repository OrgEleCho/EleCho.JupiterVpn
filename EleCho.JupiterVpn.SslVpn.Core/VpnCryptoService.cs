// EleCho.JupiterVpn.SslVpn.Core - 高性能加密服务
// 使用 Span<T> 优化内存分配

using System.Buffers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace EleCho.JupiterVpn.SslVpn;

/// <summary>
/// VPN 加密服务 - 支持 AES-CBC 加密
/// </summary>
public sealed class VpnCryptoService : IDisposable
{
    // UDPS/AES-CBC 使用的对称密钥（通常 16 字节）。
    private byte[]? _cbcKey;

    // 会话密钥（若协议需要，通常 32 字节；当前主要用于保留扩展位）。
    private byte[]? _sessionKey;

    // 会话计数器（4 字节），来自认证响应；用于构造控制包与部分 Nonce。
    private byte[] _sessionCounter = new byte[4];

    // 计数器锁：保证 GetNextCounter/SetSessionCounter 并发安全。
    private readonly Lock _counterLock = new();
    
    // AES 实例缓存：按线程复用，避免频繁分配；使用 ThreadStatic 避免某些 CLR ThreadLocal 问题。
    [ThreadStatic]
    private static Aes? _aesStatic;
    /// <summary>获取线程静态 AES 实例</summary>
    private static Aes GetAes()
    {
        if (_aesStatic is null)
        {
            _aesStatic = Aes.Create();
            _aesStatic.Mode = CipherMode.CBC;
            _aesStatic.Padding = PaddingMode.None;
        }
        return _aesStatic;
    }
    
    [ThreadStatic]
    private static byte[]? _padBufferStatic;
    // ZeroPadding 的临时缓冲区（按线程复用）。
    /// <summary>获取 ZeroPadding 临时缓冲区</summary>
    private static byte[] GetPadBuffer() => _padBufferStatic ??= new byte[2048];
    
    [ThreadStatic]
    private static NonceBuffer? _nonceBufferStatic;
    // Nonce/随机字节生成缓冲区（按线程复用）。
    /// <summary>获取随机数缓冲区</summary>
    private static NonceBuffer GetNonceBuffer() => _nonceBufferStatic ??= new NonceBuffer();
    
    private bool _disposed;

    /// <summary>设置 AES-CBC 密钥 (16字节)</summary>
    public void SetCbcKey(ReadOnlySpan<byte> key)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        // 复制一份，避免调用方持有可变缓冲区导致隐患。
        _cbcKey = key.ToArray();
    }

    /// <summary>设置会话密钥 (32字节)</summary>
    public void SetSessionKey(ReadOnlySpan<byte> key)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _sessionKey = key.ToArray();
    }

    /// <summary>设置会话计数器</summary>
    public void SetSessionCounter(ReadOnlySpan<byte> counter)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_counterLock)
        {
            // 只取前 4 字节。
            counter[..4].CopyTo(_sessionCounter);
        }
    }

    /// <summary>获取下一个会话计数器 (自动递增)</summary>
    public byte[] GetNextCounter()
    {
        lock (_counterLock)
        {
            // 返回递增前的值，随后将内部计数器 +1（大端）。
            var current = (byte[])_sessionCounter.Clone();
            BinaryHelper.IncrementBigEndian(_sessionCounter);
            return current;
        }
    }

    /// <summary>获取当前计数器的副本</summary>
    public byte[] GetCurrentCounter()
    {
        lock (_counterLock)
        {
            return (byte[])_sessionCounter.Clone();
        }
    }

    /// <summary>
    /// AES-CBC 加密 (Zero Padding)
    /// 返回租借的缓冲区，调用者需要归还
    /// </summary>
    public int EncryptAesCbc(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> iv, Span<byte> ciphertext)
    {
        if (_cbcKey is null) return 0;

        var aes = GetAes();
        aes.Key = _cbcKey;

        // 计算填充后的长度（对齐 16 字节，PaddingMode=None，因此手动 zero-pad）。
        int paddedLength = (plaintext.Length + 15) & ~15;
        if (ciphertext.Length < paddedLength) return 0;

        var paddedSpan = GetPadBufferSpan(paddedLength);
        plaintext.CopyTo(paddedSpan);
        paddedSpan.Slice(plaintext.Length, paddedLength - plaintext.Length).Clear();

        return aes.EncryptCbc(paddedSpan.Slice(0, paddedLength), iv, ciphertext, PaddingMode.None);
    }

    /// <summary>
    /// AES-CBC 加密 (Zero Padding) - 返回新数组
    /// </summary>
    public byte[]? EncryptAesCbc(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> iv)
    {
        if (_cbcKey is null) return null;

        int paddedLength = (plaintext.Length + 15) & ~15;
        var ciphertext = new byte[paddedLength];
        
        int written = EncryptAesCbc(plaintext, iv, ciphertext);
        return written > 0 ? ciphertext : null;
    }

    /// <summary>
    /// AES-CBC 解密 (Zero Padding)
    /// </summary>
    public int DecryptAesCbc(ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> iv, Span<byte> plaintext)
    {
        if (_cbcKey is null) return 0;
        if (ciphertext.Length % 16 != 0) return 0;
        if (plaintext.Length < ciphertext.Length) return 0;

        var aes = GetAes();
        aes.Key = _cbcKey;

        return aes.DecryptCbc(ciphertext, iv, plaintext, PaddingMode.None);
    }

    /// <summary>
    /// AES-CBC 解密 (Zero Padding) - 返回新数组
    /// </summary>
    public byte[]? DecryptAesCbc(ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> iv)
    {
        if (_cbcKey is null || ciphertext.Length % 16 != 0) return null;

        var plaintext = new byte[ciphertext.Length];
        int written = DecryptAesCbc(ciphertext, iv, plaintext);
        return written > 0 ? plaintext : null;
    }

    /// <summary>
    /// 生成 CHIV Nonce (16字节)
    /// [SessionCounter 4B] + [Random 12B]
    /// </summary>
    public void GenerateChivNonce(Span<byte> nonce)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(nonce.Length, 16);
        
        lock (_counterLock)
        {
            _sessionCounter.CopyTo(nonce);
        }
        // Nonce 后 12 字节使用随机数。
        FillNonceRandom(nonce[4..16]);
    }

    /// <summary>生成 CHIV Nonce - 返回新数组</summary>
    public byte[] GenerateChivNonce()
    {
        var nonce = new byte[16];
        GenerateChivNonce(nonce);
        return nonce;
    }

    /// <summary>确保 ZeroPadding 缓冲区长度足够</summary>
    private Span<byte> GetPadBufferSpan(int requiredLength)
    {
        // 保证线程本地缓冲区足够大。
        var buffer = GetPadBuffer();
        if (buffer.Length < requiredLength)
        {
            buffer = new byte[requiredLength];
            _padBufferStatic = buffer;
        }
        return buffer.AsSpan(0, requiredLength);
    }

    /// <summary>填充随机 Nonce 字节</summary>
    private void FillNonceRandom(Span<byte> dst)
    {
        // 通过缓冲区批量填充，减少 RandomNumberGenerator 调用次数。
        var nonceBuffer = GetNonceBuffer();
        nonceBuffer.Fill(dst);
    }

    private sealed class NonceBuffer
    {
        // 随机数缓存区。
        private byte[] _buffer = new byte[4096];

        // 当前读取位置；当耗尽后重新填充随机数。
        private int _index = 4096;

        /// <summary>将随机数写入目标缓冲区</summary>
        public void Fill(Span<byte> dst)
        {
            // 将随机数写入 dst（可能跨越多个 buffer 补充）。
            int remaining = dst.Length;
            int offset = 0;

            while (remaining > 0)
            {
                if (_index >= _buffer.Length)
                {
                    RandomNumberGenerator.Fill(_buffer);
                    _index = 0;
                }

                int take = Math.Min(remaining, _buffer.Length - _index);
                _buffer.AsSpan(_index, take).CopyTo(dst.Slice(offset, take));
                _index += take;
                offset += take;
                remaining -= take;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        // 尽力清理敏感数据。
        if (_cbcKey is not null)
        {
            CryptographicOperations.ZeroMemory(_cbcKey);
            _cbcKey = null;
        }
        if (_sessionKey is not null)
        {
            CryptographicOperations.ZeroMemory(_sessionKey);
            _sessionKey = null;
        }
        CryptographicOperations.ZeroMemory(_sessionCounter);
        
        // Note: ThreadStatic Aes instances will be cleaned up when threads exit
    }
}
