// https://raw.githubusercontent.com/WoW-Tools/CascLib/master/CascLib/RootHandlers/MNDXRootHandler.cs

namespace TACTLib.Core.Product.MNDX;

// the fields are filled by reading the struct's bytes from the file, which the compiler can't see
#pragma warning disable CS0649
internal struct TRIPLET
{
    public int BaseValue;
    public int Value2;
    public int Value3;
}
#pragma warning restore CS0649
