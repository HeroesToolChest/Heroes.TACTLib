using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using TACTLib.Client;
using TACTLib.Exceptions;
using TACTLib.Helpers;

namespace TACTLib.Core;

public static class BLTEDecoder
{
    private const byte EncryptionSalsa20 = (byte)'S';
    private const byte EncryptionArc4 = (byte)'A';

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

    public static byte[] Decode(ClientHandler? client, Span<byte> src)
    {
        return DecodeCore(client, src, false, out _);
    }

    /// <summary>
    /// Decodes into an array rented from <see cref="ArrayPool{T}.Shared"/> if the data is not too large (see <see cref="PooledMemoryStream.ShouldPool"/>).
    /// A rented array may be longer than the decoded data. When <paramref name="isPooled"/> is <see langword="true"/>, the caller returns the array to the pool when it is done with it.
    /// </summary>
    /// <param name="client">The client, for the decryption keys.</param>
    /// <param name="src">The encoded data.</param>
    /// <param name="decodedSize">The length of the decoded data at the start of the returned array.</param>
    /// <param name="isPooled">Whether the returned array was rented from the pool.</param>
    /// <returns>The decoded data.</returns>
    internal static byte[] DecodePooled(ClientHandler? client, Span<byte> src, out int decodedSize, out bool isPooled)
    {
        var output = DecodeCore(client, src, true, out decodedSize);
        isPooled = PooledMemoryStream.ShouldPool(decodedSize);
        return output;
    }

    private static unsafe byte[] DecodeCore(ClientHandler? client, Span<byte> src, bool pooled, out int decodedSize)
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
            if (blocks.Length > 1 && decodedSize >= ParallelDecodeMinSize)
            {
                DecodeBlocksInParallel(client, span, blocks, output, decodedSize);
                return output;
            }

            var outputSlice = output.AsSpan(0, decodedSize);

            for (var i = 0; i < blocks.Length; i++)
            {
                var block = blocks[i];
                var encodedBlockData = SpanHelper.Advance(ref span, block.m_encodedSize);
                var blockOutput = SpanHelper.Advance(ref outputSlice, block.m_decodedSize);
                HandleDataBlock(client, encodedBlockData, blockOutput, i);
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
    /// A file that decodes to at least this many bytes, and has more than one block, has its blocks decoded in parallel.
    /// </summary>
    private const int ParallelDecodeMinSize = 1024 * 1024;

    // Each block is decoded on its own (decryption uses the block index, not the previous block), into its own part of the output.
    private static unsafe void DecodeBlocksInParallel(ClientHandler? client, Span<byte> encoded, ReadOnlySpan<DataBlock> blocks, byte[] output, int decodedSize)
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

            Parallel.For(0, encodedSizes.Length, i =>
            {
                try
                {
                    var blockInput = new Span<byte>((byte*)encodedAddress + encodedOffsets[i], encodedSizes[i]);
                    var blockOutput = new Span<byte>((byte*)outputAddress + decodedOffsets[i], decodedSizes[i]);
                    HandleDataBlock(client, blockInput, blockOutput, i);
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

    private static void HandleDataBlock(ClientHandler? client, Span<byte> inputData, Span<byte> outputData, int blockIndex)
    {
        var blockType = (char)SpanHelper.ReadByte(ref inputData);
        switch (blockType)
        {
            case 'E': // E (encrypted)
                var decrypted = Decrypt(client, inputData, blockIndex);
                HandleDataBlock(client, decrypted, outputData, blockIndex);
                break;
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

    private static Span<byte> Decrypt(ClientHandler? client, Span<byte> data, int blockIndex)
    {
        var keyNameSize = SpanHelper.ReadByte(ref data);
        if (keyNameSize != 8)
            throw new BLTEDecoderException(null, $"keyNameSize != 8. got {keyNameSize}");

        var keyNameData = SpanHelper.Advance(ref data, keyNameSize);
        var keyName = BinaryPrimitives.ReadUInt64LittleEndian(keyNameData);

        if (client == null)
        {
            throw new Exception("ClientHandler was not passed to BLTEDecoder, decryption key lookup is not possible");
        }

        var key = client.ConfigHandler.Keyring.GetKey(keyName);
        if (key == null)
            throw new BLTEKeyException(keyName);

        var ivPartSize = SpanHelper.ReadByte(ref data);
        if (ivPartSize != 4 && ivPartSize != 8)
            throw new BLTEDecoderException(null, $"ivPartSize should be 4 or 8. got {ivPartSize}");
        var ivPart = SpanHelper.Advance(ref data, ivPartSize);

        var encType = SpanHelper.ReadByte(ref data);
        if (encType != EncryptionSalsa20 && encType != EncryptionArc4) // 'S' or 'A'
            throw new BLTEDecoderException(null, $"encType != ENCRYPTION_SALSA20 && encType != ENCRYPTION_ARC4. got {(char)encType}");

        // expand to 8 bytes
        Span<byte> iv = stackalloc byte[Salsa20.IV_SIZE];
        ivPart.CopyTo(iv);

        // augment low dword of iv using blockIndex
        MemoryMarshal.AsRef<uint>(iv) ^= (uint)blockIndex;
        // alternative impl
        //for (int shift = 0, i = 0; i < sizeof(int); shift += 8, i++) iv2[i] ^= (byte) ((blockIndex >> shift) & 0xFF);

        switch (encType)
        {
            case EncryptionSalsa20:
                {
                    var decryptor = new Salsa20(key, iv);
                    decryptor.TransformBlocks(data, data);
                    return data;
                }
            default:
                {
                    throw new BLTEDecoderException(null, $"encType {(char)encType} not implemented");
                }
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