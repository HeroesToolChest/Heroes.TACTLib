using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using TACTLib.Exceptions;
using TACTLib.Helpers;

namespace TACTLib.Core;

public static class BLTEDecoder
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Header
    {
        public uint m_magic;
        public int m_frameHeaderSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FrameHeader
    {
        public byte m_format;
        public UInt24BE m_blockCount;
    }

    public static byte[] Decode(Span<byte> src)
    {
        return DecodeCore(src, false, -1, out _);
    }

    /// <summary>
    /// Decodes into an array rented from <see cref="ArrayPool{T}.Shared"/> if the data is not too large (see <see cref="PooledMemoryStream.ShouldPool"/>).
    /// A rented array may be longer than the decoded data. When <paramref name="isPooled"/> is <see langword="true"/>, the caller returns the array to the pool when it is done with it.
    /// </summary>
    /// <param name="src">The encoded data.</param>
    /// <param name="maxDegreeOfParallelism">The most threads the blocks of a large file are decoded on; -1 does not limit it, and 1 decodes them on the calling thread.</param>
    /// <param name="decodedSize">The length of the decoded data at the start of the returned array.</param>
    /// <param name="isPooled">Whether the returned array was rented from the pool.</param>
    /// <returns>The decoded data.</returns>
    internal static byte[] DecodePooled(Span<byte> src, int maxDegreeOfParallelism, out int decodedSize, out bool isPooled)
    {
        var output = DecodeCore(src, true, maxDegreeOfParallelism, out decodedSize);
        isPooled = PooledMemoryStream.ShouldPool(decodedSize);
        return output;
    }

    private static unsafe byte[] DecodeCore(Span<byte> src, bool pooled, int maxDegreeOfParallelism, out int decodedSize)
    {
        if (src.IsEmpty) throw new ArgumentNullException(nameof(src));

        var span = src;

        ref var header = ref SpanHelper.ReadStruct<Header>(ref span);
        if (BitConverter.IsLittleEndian) header.m_frameHeaderSize = BinaryPrimitives.ReverseEndianness(header.m_frameHeaderSize);

        if (header.m_magic != BLTEStream.Magic) throw new BLTEDecoderException(null, $"frame header mismatch (bad BLTE file) {header.m_magic:X}");

        scoped ReadOnlySpan<DataBlock> blocks;
        if (header.m_frameHeaderSize > 0)
        {
            var frameHeaderSpan = SpanHelper.Advance(ref span, header.m_frameHeaderSize - 8);
            ref var frameHeader = ref SpanHelper.ReadStruct<FrameHeader>(ref frameHeaderSpan);

            var numBlocks = frameHeader.m_blockCount.ToInt();
            if (frameHeader.m_format != 0x0F || numBlocks == 0)
                throw new BLTEDecoderException(null, "bad table format 0x{0:x2}, numBlocks {1}", frameHeader.m_format, numBlocks);

            // ReSharper disable once InconsistentNaming
            var blocksRW = MemoryMarshal.Cast<byte, DataBlock>(frameHeaderSpan);
            if (BitConverter.IsLittleEndian)
            {
                for (var i = 0; i < numBlocks; i++)
                {
                    blocksRW[i].m_encodedSize = BinaryPrimitives.ReverseEndianness(blocksRW[i].m_encodedSize);
                    blocksRW[i].m_decodedSize = BinaryPrimitives.ReverseEndianness(blocksRW[i].m_decodedSize);
                }
            }
            blocks = blocksRW;
        }
        else
        {
            blocks = stackalloc DataBlock[1]
            {
                new DataBlock
                {
                    m_encodedSize = src.Length - 8,
                    m_decodedSize = src.Length - 8 - 1,
                    m_md5 = default,
                }
            };
        }

        decodedSize = 0;
        foreach (var block in blocks)
        {
            decodedSize += block.m_decodedSize;
        }

        pooled &= PooledMemoryStream.ShouldPool(decodedSize);
        var output = pooled ? ArrayPool<byte>.Shared.Rent(decodedSize) : GC.AllocateUninitializedArray<byte>(decodedSize);
        try
        {
            if (maxDegreeOfParallelism != 1 && blocks.Length > 1 && decodedSize >= ParallelDecodeMinSize)
            {
                DecodeBlocksInParallel(span, blocks, output, decodedSize, maxDegreeOfParallelism);
                return output;
            }

            var outputSlice = output.AsSpan(0, decodedSize);

            for (var i = 0; i < blocks.Length; i++)
            {
                var block = blocks[i];
                var encodedBlockData = SpanHelper.Advance(ref span, block.m_encodedSize);
                var blockOutput = SpanHelper.Advance(ref outputSlice, block.m_decodedSize);
                HandleDataBlock(encodedBlockData, blockOutput, i);
            }

            if (!outputSlice.IsEmpty)
            {
                // don't let uninitialized data leak back to caller
                throw new InvalidDataException("remaining data after decoding all blocks");
            }
            return output;
        }
        catch
        {
            if (pooled) ArrayPool<byte>.Shared.Return(output);
            throw;
        }
    }

    /// <summary>
    /// A file that decodes to at least this many bytes, and has more than one block, has its blocks decoded in parallel (unless the parallelism is 1).
    /// </summary>
    private const int ParallelDecodeMinSize = 1024 * 1024;

    // Each block is decoded on its own (decryption uses the block index, not the previous block), into its own part of the output.
    private static unsafe void DecodeBlocksInParallel(Span<byte> encoded, ReadOnlySpan<DataBlock> blocks, byte[] output, int decodedSize, int maxDegreeOfParallelism)
    {
        var encodedOffsets = new int[blocks.Length];
        var encodedSizes = new int[blocks.Length];
        var decodedOffsets = new int[blocks.Length];
        var decodedSizes = new int[blocks.Length];

        // the same bounds checks as the sequential loop, before anything is decoded
        var remainingEncoded = encoded;
        var remainingOutput = output.AsSpan(0, decodedSize);
        var encodedPos = 0;
        var decodedPos = 0;
        for (var i = 0; i < blocks.Length; i++)
        {
            SpanHelper.Advance(ref remainingEncoded, blocks[i].m_encodedSize);
            SpanHelper.Advance(ref remainingOutput, blocks[i].m_decodedSize);

            encodedOffsets[i] = encodedPos;
            encodedSizes[i] = blocks[i].m_encodedSize;
            decodedOffsets[i] = decodedPos;
            decodedSizes[i] = blocks[i].m_decodedSize;

            encodedPos += encodedSizes[i];
            decodedPos += decodedSizes[i];
        }

        if (!remainingOutput.IsEmpty)
        {
            // don't let uninitialized data leak back to caller
            throw new InvalidDataException("remaining data after decoding all blocks");
        }

        // the error of the first block that fails, as decoding them in order would throw
        var errors = new Exception?[blocks.Length];

        fixed (byte* pEncoded = encoded)
        fixed (byte* pOutput = output)
        {
            var encodedAddress = (nint)pEncoded;
            var outputAddress = (nint)pOutput;

            Parallel.For(0, encodedSizes.Length, new ParallelOptions { MaxDegreeOfParallelism = maxDegreeOfParallelism }, i =>
            {
                try
                {
                    var blockInput = new Span<byte>((byte*)encodedAddress + encodedOffsets[i], encodedSizes[i]);
                    var blockOutput = new Span<byte>((byte*)outputAddress + decodedOffsets[i], decodedSizes[i]);
                    HandleDataBlock(blockInput, blockOutput, i);
                }
                catch (Exception e)
                {
                    errors[i] = e;
                }
            });
        }

        foreach (var error in errors)
        {
            if (error != null) ExceptionDispatchInfo.Capture(error).Throw();
        }
    }

    private static void HandleDataBlock(Span<byte> inputData, Span<byte> outputData, int blockIndex)
    {
        var blockType = (char)SpanHelper.ReadByte(ref inputData);
        switch (blockType)
        {
            case 'E': // E (encrypted); no file of Heroes of the Storm is encrypted
                throw new BLTEDecoderException(null, "encrypted BLTE blocks are not supported");
            case 'N': // N (not compressed)
                if (outputData.Length != inputData.Length) throw new InvalidDataException();
                inputData.CopyTo(outputData);
                break;
            case 'Z': // Z (zlib compressed)
                Decompress(inputData, outputData);
                break;
            case 'F': // F (frame, recursive)
                throw new BLTEDecoderException(null, "DecoderFrame not implemented");
            default:
                throw new BLTEDecoderException(null, $"unknown BLTE block type {blockType} (0x{(byte)blockType:X2})!");
        }
    }

    private static unsafe void Decompress(ReadOnlySpan<byte> input, Span<byte> output)
    {
        fixed (byte* pBuffer = input)
        {
            using var unmanagedInputStream = new UnmanagedMemoryStream(pBuffer, input.Length, input.Length, FileAccess.Read);
            using var zlibStream = new ZLibStream(unmanagedInputStream, CompressionMode.Decompress);
            zlibStream.DefinitelyRead(output);
        }
    }
}