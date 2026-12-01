using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Vintagestory.Common.Convert;

namespace VintageHorizons;

/// <summary>
/// Native Zstandard codec backed by Vintage Story's own bundled <c>libzstd</c> via
/// <see cref="ZstdNative"/>. Zero extra dependencies and zero redistributable native
/// libraries: the game already loads and resolves <c>libzstd</c> on every platform.
///
/// Contexts are pooled in bounded static <see cref="ConcurrentBag{T}"/> collections gated
/// by fixed-capacity semaphores rather than <c>[ThreadStatic]</c> fields because
/// <see cref="ZstdNative"/> exposes no <c>ZSTD_free*</c> import; this caps total native
/// contexts created for the process lifetime and reuses them across thread restarts.
/// </summary>
internal static unsafe class LodZstdCodec
{
    internal const int DefaultCompressionLevel = 3;

    /// <summary>Standard Zstandard frame magic (little-endian). Rejects skippable frames and garbage.</summary>
    internal const uint FrameMagic = 0xFD2FB528u;

    /// <summary>Zstd sentinel values from <c>zstd.h</c> for unknown or invalid frame content size.</summary>
    const ulong ContentSizeUnknown = ulong.MaxValue;
    const ulong ContentSizeError = ulong.MaxValue - 1UL;

    /// <summary>
    /// Hard upper bound on native compressor and decompressor contexts ever created in this process.
    /// Typical concurrency is 1-3 threads (storage worker, server assist reader, main thread).
    /// </summary>
    internal static readonly int MaxPooledContexts = Math.Clamp(Environment.ProcessorCount, 4, 16);

    /// <summary>
    /// Maximum per-thread scratch size retained across calls (G257-G268). Normal sections
    /// stay under 256 KiB and reuse the scratch with zero steady-state array allocations;
    /// rare larger sections use a one-shot array that returns to GC immediately.
    /// </summary>
    internal const int RetainScratchMaxBytes = 256 * 1024;

    static readonly SemaphoreSlim CompressorGate = new(MaxPooledContexts, MaxPooledContexts);
    static readonly SemaphoreSlim DecompressorGate = new(MaxPooledContexts, MaxPooledContexts);
    static readonly ConcurrentBag<nint> CompressorPool = new();
    static readonly ConcurrentBag<nint> DecompressorPool = new();

    // Wrap the NoInlining probe inside a try/catch lambda so even JIT-time TypeLoadException or
    // MissingMethodException (if a future game update changes ZstdNative) caches `false` instead
    // of caching an exception in Lazy<bool>.
    static readonly Lazy<bool> ProbeResult = new(
        static () =>
        {
            try { return ProbeNativeZstd(); }
            catch { return false; }
        },
        LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>Test seam to simulate an install where native libzstd failed to load.</summary>
    internal static bool ForceUnavailableForTest;

    /// <summary>Test seam to simulate ZSTD_createCCtx/ZSTD_createDCtx returning null after probe.</summary>
    internal static bool ForceNativeContextAllocFailureForTest;

    /// <summary>True when the game's bundled <c>libzstd</c> loaded and passed a self-test.</summary>
    internal static bool Available => !ForceUnavailableForTest && ProbeResult.Value;

    /// <summary>
    /// Separate per-thread scratch slots for encode, compress, and decode so nested calls
    /// (such as <see cref="LodStore.TranscodeV5ToV4"/>) can never alias one another.
    /// </summary>
    [ThreadStatic] static byte[]? encodeScratch;
    [ThreadStatic] static byte[]? compressScratch;
    [ThreadStatic] static byte[]? decodeScratch;

    internal static int EncodeScratchCapacityForCurrentThread => encodeScratch?.Length ?? 0;
    internal static int CompressScratchCapacityForCurrentThread => compressScratch?.Length ?? 0;
    internal static int DecodeScratchCapacityForCurrentThread => decodeScratch?.Length ?? 0;

    internal static void ClearThreadScratch()
    {
        encodeScratch = null;
        compressScratch = null;
        decodeScratch = null;
    }

    internal static byte[] RentEncodeScratch(int minLength) =>
        RentBoundedScratch(ref encodeScratch, minLength);

    internal static byte[] RentDecodeScratch(int minLength) =>
        RentBoundedScratch(ref decodeScratch, minLength);

    static byte[] RentBoundedScratch(ref byte[]? slot, int minLength)
    {
        if (minLength <= RetainScratchMaxBytes)
        {
            if (slot == null || slot.Length < minLength)
            {
                int size = 16 * 1024;
                while (size < minLength && size < RetainScratchMaxBytes) size <<= 1;
                if (size < minLength) size = minLength;
                if (size > RetainScratchMaxBytes) size = RetainScratchMaxBytes;
                slot = new byte[size];
            }
            return slot;
        }

        // Outlier larger than the retention ceiling: never grow or pin the thread-static buffer.
        return new byte[minLength];
    }

    static bool IsError(nuint code) => code >= unchecked((nuint)(-(nint)4096));

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool ProbeNativeZstd()
    {
        if (ZstdNative.ZSTD_versionNumber() == 0) return false;
        ReadOnlySpan<byte> sample = "vintagehorizons-zstd-probe-payload-0123456789"u8;
        byte[]? frame = TryCompressRawCore(sample, DefaultCompressionLevel);
        if (frame == null || frame.Length < 4 || !IsSingleZstdFrame(frame)) return false;
        Span<byte> roundtrip = stackalloc byte[sample.Length];
        return TryDecompressExactCore(frame, roundtrip) && roundtrip.SequenceEqual(sample);
    }

    /// <summary>
    /// Verify via RFC 8878 §3.1.1 that <paramref name="frame"/> consists of exactly one
    /// standard Zstandard frame with zero trailing frames (including skippable or empty
    /// frames) or trailing bytes.
    /// </summary>
    internal static bool IsSingleZstdFrame(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 5 || BinaryPrimitives.ReadUInt32LittleEndian(frame) != FrameMagic)
            return false;

        int pos = 4;
        byte fhd = frame[pos++];
        int fcsFlag = (fhd >> 6) & 3;
        bool singleSegment = ((fhd >> 5) & 1) != 0;
        // Unused (bit 4) and Reserved (bit 3) must be 0 per RFC 8878 §3.1.1.1.1.
        if ((fhd & 0x18) != 0) return false;
        bool hasChecksum = ((fhd >> 2) & 1) != 0;
        int dictIdFlag = fhd & 3;

        if (!singleSegment)
        {
            if (pos >= frame.Length) return false;
            pos++; // Window_Descriptor
        }

        int dictIdBytes = dictIdFlag switch { 0 => 0, 1 => 1, 2 => 2, _ => 4 };
        int fcsBytes = fcsFlag switch
        {
            0 => singleSegment ? 1 : 0,
            1 => 2,
            2 => 4,
            _ => 8,
        };
        if (dictIdBytes + fcsBytes > frame.Length - pos) return false;
        pos += dictIdBytes + fcsBytes;

        while (true)
        {
            if (pos + 3 > frame.Length) return false;
            int blockHeader = frame[pos] | (frame[pos + 1] << 8) | (frame[pos + 2] << 16);
            pos += 3;

            bool lastBlock = (blockHeader & 1) != 0;
            int blockType = (blockHeader >> 1) & 3;
            int blockSize = blockHeader >> 3;

            int payloadBytes;
            if (blockType == 0 || blockType == 2) // Raw_Block or Compressed_Block
                payloadBytes = blockSize;
            else if (blockType == 1) // RLE_Block: always 1 compressed byte
                payloadBytes = 1;
            else // Reserved block type (3)
                return false;

            if (payloadBytes > frame.Length - pos) return false;
            pos += payloadBytes;
            if (lastBlock) break;
        }

        if (hasChecksum)
        {
            if (pos + 4 > frame.Length) return false;
            pos += 4;
        }

        return pos == frame.Length;
    }

    /// <summary>
    /// Compress a v5 payload into a complete v5 blob:
    /// <c>[version=5 (1B)][uncompressedLength LE (4B)][single Zstd frame]</c>.
    /// </summary>
    internal static byte[]? TryCompressV5Blob(ReadOnlySpan<byte> payload, int level = DefaultCompressionLevel)
    {
        if (!Available || payload.Length <= 0 || payload.Length > LodStore.MaxUnpackedSectionBytes)
            return null;

        try { return TryCompressV5BlobCore(payload, level); }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static byte[]? TryCompressV5BlobCore(ReadOnlySpan<byte> payload, int level)
    {
        nuint bound = ZstdNative.ZSTD_compressBound((nuint)payload.Length);
        if (IsError(bound) || bound == 0 || bound > (nuint)(int.MaxValue - LodStore.V5HeaderBytes))
            return null;

        byte[] dst = RentBoundedScratch(ref compressScratch, (int)bound);
        if (!TryRentCompressor(out nint cctx)) return null;

        nuint written;
        try
        {
            fixed (byte* srcPtr = payload)
            fixed (byte* dstPtr = dst)
            {
                written = ZstdNative.ZSTD_compressCCtx(
                    (ZstdNative.ZstdCCtx*)cctx,
                    dstPtr, (nuint)dst.Length,
                    srcPtr, (nuint)payload.Length,
                    level);
            }
        }
        finally
        {
            ReturnCompressor(cctx);
        }

        if (IsError(written) || written == 0 || written > (nuint)dst.Length)
            return null;

        int frameLen = (int)written;
        var blob = new byte[LodStore.V5HeaderBytes + frameLen];
        blob[0] = LodStore.CurrentBlobFormatVersion;
        BinaryPrimitives.WriteUInt32LittleEndian(
            blob.AsSpan(1, sizeof(uint)), (uint)payload.Length);
        dst.AsSpan(0, frameLen).CopyTo(blob.AsSpan(LodStore.V5HeaderBytes));
        return blob;
    }

    /// <summary>Compress a raw payload into a standalone Zstd frame (used by startup probe and tests).</summary>
    internal static byte[]? TryCompressRaw(ReadOnlySpan<byte> payload, int level = DefaultCompressionLevel)
    {
        if (!Available || payload.Length < 0 || payload.Length > LodStore.MaxUnpackedSectionBytes)
            return null;

        try { return TryCompressRawCore(payload, level); }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static byte[]? TryCompressRawCore(ReadOnlySpan<byte> payload, int level)
    {
        nuint bound = ZstdNative.ZSTD_compressBound((nuint)payload.Length);
        if (IsError(bound) || bound == 0 || bound > int.MaxValue) return null;

        byte[] dst = RentBoundedScratch(ref compressScratch, (int)bound);
        if (!TryRentCompressor(out nint cctx)) return null;

        nuint written;
        try
        {
            fixed (byte* srcPtr = payload)
            fixed (byte* dstPtr = dst)
            {
                written = ZstdNative.ZSTD_compressCCtx(
                    (ZstdNative.ZstdCCtx*)cctx,
                    dstPtr, (nuint)dst.Length,
                    srcPtr, (nuint)payload.Length,
                    level);
            }
        }
        finally
        {
            ReturnCompressor(cctx);
        }

        if (IsError(written) || written == 0 || written > (nuint)dst.Length)
            return null;

        var frame = new byte[(int)written];
        dst.AsSpan(0, frame.Length).CopyTo(frame);
        return frame;
    }

    /// <summary>
    /// Inspect the Zstd frame header's declared content size before allocating a decode buffer.
    /// Rejects skippable frames, multi-frame concatenations, trailing bytes, unknown content sizes,
    /// and error sentinels.
    /// </summary>
    internal static bool TryPeekFrameContentSize(ReadOnlySpan<byte> frame, out ulong contentSize)
    {
        contentSize = 0;
        if (!Available) return false;
        try { return TryPeekFrameContentSizeCore(frame, out contentSize); }
        catch (Exception e) when (e is not OutOfMemoryException) { return false; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool TryPeekFrameContentSizeCore(ReadOnlySpan<byte> frame, out ulong contentSize)
    {
        contentSize = 0;
        if (!IsSingleZstdFrame(frame)) return false;

        ulong size;
        fixed (byte* srcPtr = frame)
        {
            size = ZstdNative.ZSTD_getFrameContentSize(srcPtr, (nuint)frame.Length);
        }
        if (size == ContentSizeUnknown || size == ContentSizeError) return false;
        contentSize = size;
        return true;
    }

    /// <summary>
    /// Decompress a single Zstd frame into <paramref name="dst"/>, requiring single-frame
    /// framing, matching declared content size, and exact decompressed byte count.
    /// </summary>
    internal static bool TryDecompressExact(ReadOnlySpan<byte> frame, Span<byte> dst)
    {
        if (!Available) return false;
        try { return TryDecompressExactCore(frame, dst); }
        catch (Exception e) when (e is not OutOfMemoryException) { return false; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool TryDecompressExactCore(ReadOnlySpan<byte> frame, Span<byte> dst)
    {
        if (dst.Length <= 0 || dst.Length > LodStore.MaxUnpackedSectionBytes)
            return false;
        if (!TryPeekFrameContentSizeCore(frame, out ulong frameSize) || frameSize != (ulong)dst.Length)
            return false;

        if (!TryRentDecompressor(out nint dctx)) return false;

        nuint written;
        try
        {
            fixed (byte* srcPtr = frame)
            fixed (byte* dstPtr = dst)
            {
                written = ZstdNative.ZSTD_decompressDCtx(
                    (ZstdNative.ZstdDCtx*)dctx,
                    dstPtr, (nuint)dst.Length,
                    srcPtr, (nuint)frame.Length);
            }
        }
        finally
        {
            ReturnDecompressor(dctx);
        }

        return !IsError(written) && written == (nuint)dst.Length;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool TryRentCompressor(out nint cctx)
    {
        CompressorGate.Wait();
        if (!ForceNativeContextAllocFailureForTest && CompressorPool.TryTake(out cctx) && cctx != 0)
            return true;

        try
        {
            cctx = ForceNativeContextAllocFailureForTest ? 0 : (nint)ZstdNative.ZSTD_createCCtx();
        }
        catch
        {
            CompressorGate.Release();
            throw;
        }

        if (cctx != 0) return true;
        CompressorGate.Release();
        throw new OutOfMemoryException("Native ZSTD_createCCtx returned null.");
    }

    static void ReturnCompressor(nint cctx)
    {
        if (cctx != 0) CompressorPool.Add(cctx);
        CompressorGate.Release();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool TryRentDecompressor(out nint dctx)
    {
        DecompressorGate.Wait();
        if (!ForceNativeContextAllocFailureForTest && DecompressorPool.TryTake(out dctx) && dctx != 0)
            return true;

        try
        {
            dctx = ForceNativeContextAllocFailureForTest ? 0 : (nint)ZstdNative.ZSTD_createDCtx();
        }
        catch
        {
            DecompressorGate.Release();
            throw;
        }

        if (dctx != 0) return true;
        DecompressorGate.Release();
        throw new OutOfMemoryException("Native ZSTD_createDCtx returned null.");
    }

    static void ReturnDecompressor(nint dctx)
    {
        if (dctx != 0) DecompressorPool.Add(dctx);
        DecompressorGate.Release();
    }
}
