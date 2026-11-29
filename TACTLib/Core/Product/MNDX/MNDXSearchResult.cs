using System;

// https://raw.githubusercontent.com/WoW-Tools/CascLib/master/CascLib/RootHandlers/MNDXRootHandler.cs

namespace TACTLib.Core.Product.MNDX
{
    internal class MNDXSearchResult
    {
        // the mask is kept in a reused buffer, so a lookup does not allocate a string for it
        private char[] maskBuffer = new char[256];
        private int maskLength;

        public ReadOnlySpan<char> SearchMask => maskBuffer.AsSpan(0, maskLength); // Search mask without wildcards

        public void SetSearchMask(ReadOnlySpan<char> value, bool toLowerInvariant = false)
        {
            Buffer.Init();
            if (value.Length > maskBuffer.Length) maskBuffer = new char[Math.Max(value.Length, maskBuffer.Length * 2)];
            if (toLowerInvariant) value.ToLowerInvariant(maskBuffer);
            else value.CopyTo(maskBuffer);
            maskLength = value.Length;
        }

        public string FoundPath { get; private set; }       // Found path name
        public int FileNameIndex { get; private set; }      // Index of the file name
        public SearchBuffer Buffer { get; private set; }

        public MNDXSearchResult()
        {
            Buffer = new SearchBuffer();
            SetSearchMask(ReadOnlySpan<char>.Empty);
        }

        public void SetFindResult(string szFoundPath, int dwFileNameIndex)
        {
            FoundPath = szFoundPath;
            FileNameIndex = dwFileNameIndex;
        }

        public void SetFindResult(int dwFileNameIndex)
        {
            FileNameIndex = dwFileNameIndex;
        }
    }
}
