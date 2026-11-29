using System;
using System.Collections.Generic;
using System.Text;

// https://raw.githubusercontent.com/WoW-Tools/CascLib/master/CascLib/RootHandlers/MNDXRootHandler.cs

namespace TACTLib.Core.Product.MNDX
{
    internal class SearchBuffer
    {
        // the path being built; a byte[] and a count so adding a byte and reading the result do not copy it
        private byte[] SearchResult = new byte[256];
        private int SearchResultCount;
        private List<PATH_STOP> PathStops = new List<PATH_STOP>();   // Array of path checkpoints

        public int ItemIndex { get; set; } = 0;// Current name fragment: Index to various tables
        public int CharIndex { get; set; } = 0;
        public int ItemCount { get; set; } = 0;
        public CASCSearchPhase SearchPhase { get; private set; } = CASCSearchPhase.Initializing; // 0 = initializing, 2 = searching, 4 = finished

        public string Result => Encoding.ASCII.GetString(SearchResult, 0, SearchResultCount);

        public int NumBytesFound => SearchResultCount;

        public int NumPathStops => PathStops.Count;

        public void Add(byte value)
        {
            if (SearchResultCount == SearchResult.Length) Array.Resize(ref SearchResult, SearchResult.Length * 2);
            SearchResult[SearchResultCount++] = value;
        }

        public void RemoveRange(int index)
        {
            SearchResultCount = index;
        }

        public void AddPathStop(PATH_STOP item)
        {
            PathStops.Add(item);
        }

        public PATH_STOP GetPathStop(int index)
        {
            return PathStops[index];
        }

        public void Init()
        {
            SearchPhase = CASCSearchPhase.Initializing;
        }

        public void Finish()
        {
            SearchPhase = CASCSearchPhase.Finished;
        }

        public void InitSearchBuffers()
        {
            SearchResultCount = 0;
            PathStops.Clear();

            ItemIndex = 0;
            CharIndex = 0;
            ItemCount = 0;
            SearchPhase = CASCSearchPhase.Searching;
        }
    }
}
