using System.Buffers;
using TerraVista;

internal static class VoxelPackingChecks
{
    private static void Check(bool value,string message) { if(!value) throw new Exception(message); }

    // Tracking rentals proves that interrupted client captures return their
    // scratch buffer exactly once; it avoids relying on shared pool internals.
    private sealed class Pool : ArrayPool<ushort>
    {
        internal int Rents,Returns;
        internal ushort[]? Active;
        public override ushort[] Rent(int minimumLength)
        {
            Check(Active==null,"a sliced packer rented concurrent index buffers");
            Rents++;
            return Active=new ushort[minimumLength];
        }
        public override void Return(ushort[] array,bool clearArray=false)
        {
            Check(ReferenceEquals(array,Active),"sliced packing returned an unknown or already returned buffer");
            Returns++; Active=null;
        }
    }

    public static void Run()
    {
        int count=32768;
        int[][] cases=
        [
            new int[count],
            Enumerable.Repeat(16777215,count).ToArray(),
            Enumerable.Range(0,count).Select(i=>i==count-1 ? 37 : 0).ToArray(),
            Enumerable.Range(0,count).Select(i=>(i/256)%2==0 ? 0 : 29).ToArray(),
            Enumerable.Range(0,count).Select(i=>(i/32+i/1024)%7).ToArray(),
            Enumerable.Range(0,count).Select(i=>(i*193)%16381).ToArray(),
            Enumerable.Range(0,count).Select(i=>i).ToArray(),
            Enumerable.Range(0,count).Select(i=>i%5==0 ? -3 : i%19).ToArray()
        ];
        foreach(int[] ids in cases)
        {
            var reference=VoxelVolume.Section.Pack(ids);
            var pool=new Pool();
            VoxelVolume.Section result;
            using(var packing=new VoxelVolume.Section.Packing(ids,pool))
            {
                int steps=0;
                while(!packing.Step())
                {
                    Check(packing.Result==null,"sliced pack published incomplete geometry");
                    Check(++steps<256,"sliced section failed to make bounded progress");
                }
                Check(steps>=31,"client packed a full section in an uninterrupted step");
                result=packing.Result!;
                Check(packing.Step() && ReferenceEquals(result,packing.Result),"completed packing did not remain stable");
            }
            Check(pool.Rents==pool.Returns && pool.Active==null,"completed sliced packing leaked its index buffer");
            Check(result.Bits==reference.Bits && result.Palette.AsSpan().SequenceEqual(reference.Palette) &&
                result.Words.AsSpan().SequenceEqual(reference.Words),"sliced packing changed stored palette/bitstream");
            for(int i=0;i<count;i++) Check(result.Get(i)==ids[i],"sliced packing changed measured voxel occupancy");
        }
        var varied=cases[5];
        // Interrupt every phase boundary, including immediately before finish.
        for(int stop=0;stop<76;stop++)
        {
            var pool=new Pool();
            var packing=new VoxelVolume.Section.Packing(varied,pool);
            for(int i=0;i<stop;i++) if(packing.Step()) break;
            packing.Dispose(); packing.Dispose();
            Check(pool.Rents==pool.Returns && pool.Active==null,"cancelled sliced packing leaked or double-returned scratch memory");
            bool threw=false;
            try { packing.Step(); } catch(ObjectDisposedException) { threw=true; }
            Check(threw,"disposed packing could still access a returned source/scratch buffer");
        }
        Console.WriteLine("Sliced voxel packing preserves every palette, packed word and voxel; completion and cancellation return pooled scratch exactly once.");
    }
}
