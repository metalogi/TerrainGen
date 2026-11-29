using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Sonoma.Core.Rendering
{
    // The tables of Docs/Atmosphere_Plan.md, A3, baked under Burst: the transmittance first, then the
    // ambient, which reads it. Both call AtmosphereTables' texel functions, as ManagedBake does, so the
    // two differ only by Burst's exp and the half-precision store (AtmosphereLutTests holds them
    // together within that).

    // A half-precision table in a NativeArray, as the textures hold it.
    public struct NativeHalfTable : IAtmosphereTable
    {
        [ReadOnly] public NativeArray<half4> Data;
        public int Width;

        public double3 Texel(int x, int y)
        {
            half4 h = Data[y * Width + x];
            return new double3(h.x, h.y, h.z);
        }
    }

    [BurstCompile(CompileSynchronously = true)]
    public struct AtmosphereTransmittanceJob : IJobParallelFor
    {
        public AtmosphereModel Model;
        [WriteOnly] public NativeArray<half4> Transmittance;

        public void Execute(int i)
        {
            int x = i % AtmosphereTables.TransmittanceWidth, y = i / AtmosphereTables.TransmittanceWidth;
            Transmittance[i] = new half4((float4)new double4(AtmosphereTables.TransmittanceTexel(Model, x, y), 1.0));
        }
    }

    [BurstCompile(CompileSynchronously = true)]
    public struct AtmosphereAmbientJob : IJobParallelFor
    {
        public AtmosphereModel Model;
        [ReadOnly]  public NativeArray<half4> Transmittance;
        [WriteOnly] public NativeArray<half4> Ambient;

        public void Execute(int i)
        {
            int x = i % AtmosphereTables.AmbientWidth, y = i / AtmosphereTables.AmbientWidth;
            var sun = new TableSun<NativeHalfTable>
            {
                Table = new NativeHalfTable { Data = Transmittance, Width = AtmosphereTables.TransmittanceWidth },
                Top   = Model.Air.Height,
            };
            Ambient[i] = new half4((float4)new double4(AtmosphereTables.AmbientTexel(Model, x, y, sun), 1.0));
        }
    }
}
