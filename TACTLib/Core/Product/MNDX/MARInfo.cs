// https://raw.githubusercontent.com/WoW-Tools/CascLib/master/CascLib/RootHandlers/MNDXRootHandler.cs

namespace TACTLib.Core.Product.MNDX;

// the fields are filled by reading the struct's bytes from the file, which the compiler can't see
#pragma warning disable CS0649
internal struct MARInfo
{
    public int MarIndex;
    public int MarDataSize;
    public int MarDataSizeHi;
    public int MarDataOffset;
    public int MarDataOffsetHi;
}
#pragma warning restore CS0649
