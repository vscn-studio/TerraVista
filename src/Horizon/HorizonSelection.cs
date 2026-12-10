namespace TerraVista;

internal static class HorizonSelectionSnapshot
{
    public static void Save<T>(IReadOnlyList<T> input,ref T[] snapshot,ref int snapshotCount)
    {
        if(snapshot.Length<input.Count)
        {
            int capacity=Math.Max(64,snapshot.Length);
            while(capacity<input.Count) capacity=checked(capacity*2);
            Array.Resize(ref snapshot,capacity);
        }
        for(int i=0;i<input.Count;i++) snapshot[i]=input[i];
        if(snapshotCount>input.Count) Array.Clear(snapshot,input.Count,snapshotCount-input.Count);
        snapshotCount=input.Count;
    }
}

// Pure CPU selection planner shared by the indirect renderer and geometry checks.
// It preserves the old page -> material pass -> near-to-far tile -> cluster order.
internal sealed class HorizonSelection
{
    internal readonly record struct Entry(HorizonTile Tile, object Slot, GpuCluster[] Clusters);
    internal readonly record struct PageInput(object Page, IReadOnlyList<Entry> Entries);
    internal readonly record struct DrawRange(object Page, int First, int Count, int Pass)
    {
        public bool Transparent => Pass >= 2;
        public bool Model => (Pass & 1) != 0;
    }

    private sealed class PageSnapshot
    {
        public object? Page;
        public Entry[] Entries=[];
        public int Count;

        public void Set(object page,IReadOnlyList<Entry> entries)
        {
            if(Entries.Length<entries.Count)
            {
                int capacity=Math.Max(16,Entries.Length);
                while(capacity<entries.Count) capacity=checked(capacity*2);
                Array.Resize(ref Entries,capacity);
            }
            Array.Clear(Entries,0,Count);
            Page=page;
            Count=entries.Count;
            for(int i=0;i<Count;i++) Entries[i]=entries[i];
        }

        public void Clear()
        {
            Array.Clear(Entries,0,Count);
            Count=0;
            Page=null;
        }
    }
    private readonly List<PageSnapshot> snapshot=[];
    private int snapshotCount;
    private int[] passOffsets = [];
    private readonly List<DrawRange> ranges = [];
    private GpuCluster[] bounds = [];
    private HorizonTile[] tiles = [];

    public GpuCluster[] Bounds => bounds;
    public HorizonTile[] Tiles => tiles;
    // Keep the concrete list type so hot rendering foreach loops use its
    // allocation-free struct enumerator instead of boxing through IReadOnlyList.
    public List<DrawRange> Ranges => ranges;
    public int Count { get; private set; }
    public bool HasOpaqueModels { get; private set; }

    // Returns false only when both the page sequence and every tile/slot/cluster
    // array identity are unchanged. Published slots keep their clusters immutable.
    public bool Rebuild(IReadOnlyList<PageInput> pages)
    {
        if (Matches(pages)) return false;

        if (passOffsets.Length < pages.Count * 4)
            Array.Resize(ref passOffsets, Math.Max(16, pages.Count * 8));
        ranges.Clear();
        HasOpaqueModels=false;

        int total = 0;
        for (int pageIndex = 0; pageIndex < pages.Count; pageIndex++)
            for (int entryIndex = 0; entryIndex < pages[pageIndex].Entries.Count; entryIndex++)
                total = checked(total + pages[pageIndex].Entries[entryIndex].Clusters.Length);
        EnsureOutput(total);

        Span<int> passCounts = stackalloc int[4];
        int cursor = 0;
        for (int pageIndex = 0; pageIndex < pages.Count; pageIndex++)
        {
            passCounts.Clear();
            var entries = pages[pageIndex].Entries;
            for (int entryIndex = 0; entryIndex < entries.Count; entryIndex++)
            {
                var item = entries[entryIndex];
                foreach (var cluster in item.Clusters)
                    passCounts[Pass(cluster.Direction)]++;
            }

            int offset = pageIndex * 4;
            HasOpaqueModels |= passCounts[1]>0;
            for (int pass = 0; pass < 4; pass++)
            {
                passOffsets[offset + pass] = cursor;
                int amount = passCounts[pass];
                if (amount != 0) ranges.Add(new(pages[pageIndex].Page, cursor, amount, pass));
                cursor += amount;
            }
        }

        Count = cursor;
        Span<int> write = stackalloc int[4];
        for (int pageIndex = 0; pageIndex < pages.Count; pageIndex++)
        {
            int offset = pageIndex * 4;
            for (int pass = 0; pass < 4; pass++) write[pass] = passOffsets[offset + pass];
            var entries = pages[pageIndex].Entries;
            for (int entryIndex = 0; entryIndex < entries.Count; entryIndex++)
            {
                var item = entries[entryIndex];
                foreach (var cluster in item.Clusters)
                {
                    int pass = Pass(cluster.Direction);
                    int destination = write[pass]++;
                    bounds[destination] = cluster;
                    tiles[destination] = item.Tile;
                }
            }
        }

        while(snapshot.Count<pages.Count) snapshot.Add(new());
        for (int i = 0; i < pages.Count; i++)
            snapshot[i].Set(pages[i].Page,pages[i].Entries);
        for(int i=pages.Count;i<snapshot.Count;i++) snapshot[i].Clear();
        snapshotCount=pages.Count;
        return true;
    }

    private bool Matches(IReadOnlyList<PageInput> pages)
    {
        if (pages.Count != snapshotCount) return false;
        for (int i = 0; i < pages.Count; i++)
        {
            var page = pages[i];
            var previous = snapshot[i];
            if (!ReferenceEquals(page.Page, previous.Page) || page.Entries.Count != previous.Count) return false;
            for (int j = 0; j < previous.Count; j++)
            {
                var current = page.Entries[j];
                var old = previous.Entries[j];
                if (current.Tile != old.Tile || !ReferenceEquals(current.Slot, old.Slot) ||
                    !ReferenceEquals(current.Clusters, old.Clusters)) return false;
            }
        }
        return true;
    }

    private void EnsureOutput(int required)
    {
        if (bounds.Length >= required) return;
        int capacity = Math.Max(64, bounds.Length);
        while (capacity < required) capacity = checked(capacity * 2);
        Array.Resize(ref bounds, capacity);
        Array.Resize(ref tiles, capacity);
    }

    private static int Pass(int direction) => (direction >= 8 ? 2 : 0) | (direction is 7 or 9 ? 1 : 0);
}
