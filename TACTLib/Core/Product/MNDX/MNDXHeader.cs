// https://raw.githubusercontent.com/WoW-Tools/CascLib/master/CascLib/RootHandlers/MNDXRootHandler.cs

namespace TACTLib.Core.Product.MNDX;

// the fields are filled by reading the struct's bytes from the file, which the compiler can't see
#pragma warning disable CS0649
internal struct MNDXHeader
{
    public int Signature;                            // 'MNDX'
    public int HeaderVersion;                        // Must be <= 2
    public int FormatVersion;
}
#pragma warning restore CS0649
