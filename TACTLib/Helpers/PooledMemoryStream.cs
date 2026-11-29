using System.Buffers;

namespace TACTLib.Helpers;

/// <summary>
/// A read-only <see cref="MemoryStream"/> over an array rented from <see cref="ArrayPool{T}.Shared"/>, which is returned to the pool when the stream is disposed.
/// </summary>
/// <remarks>
/// Decoding a file into a new array for each open puts large files on the large object heap, which makes the GC run full collections.
/// After disposal the array may be reused for another file, so <see cref="ToArray"/> throws instead of copying it, unlike <see cref="MemoryStream"/>.
/// A stream that is not disposed keeps its array, which is then collected as usual.
/// </remarks>
internal sealed class PooledMemoryStream : MemoryStream
{
    /// <summary>
    /// The largest buffer that is rented, 16 MiB. The pool keeps the arrays it is given back, rounded up to a power of two,
    /// so a larger file that is read once (such as the encoding table or the root file) is allocated as usual instead.
    /// </summary>
    public const int MaxPooledLength = 16 * 1024 * 1024;

    private byte[]? _rentedArray;

    /// <summary>
    /// Gets a value indicating whether a buffer of <paramref name="length"/> bytes is rented from the pool.
    /// </summary>
    public static bool ShouldPool(int length) => length > 0 && length <= MaxPooledLength;

    /// <param name="rentedArray">The rented array. The stream owns it from now on.</param>
    /// <param name="length">The length of the data at the start of <paramref name="rentedArray"/>.</param>
    public PooledMemoryStream(byte[] rentedArray, int length)
        : base(rentedArray, 0, length, false, false)
    {
        _rentedArray = rentedArray;
    }

    public override byte[] ToArray()
    {
        ObjectDisposedException.ThrowIf(_rentedArray is null, this);
        return base.ToArray();
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        var rentedArray = Interlocked.Exchange(ref _rentedArray, null);
        if (rentedArray is not null)
        {
            ArrayPool<byte>.Shared.Return(rentedArray);
        }
    }
}
