namespace TACTLib.Container;

public interface IContainerHandler : IDisposable
{
    ArraySegment<byte>? OpenEKey(FullEKey ekey, int eSize);
    bool CheckResidency(FullEKey ekey);
}