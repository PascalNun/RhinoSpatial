using RhinoSpatial.Core;

namespace RhinoSpatial
{
    /// <summary>
    /// Marks solves of one component so a superseded or cancelled solve cannot
    /// publish into shared caches after a newer solve has started. Generation
    /// changes and publications pass through the shared study lifetime boundary,
    /// which makes the currency check and the cache mutation one atomic step.
    /// </summary>
    internal sealed class SpatialSolveGate
    {
        private int _generation;

        public int BeginSolve()
        {
            lock (SpatialStudyLifetime.Sync)
            {
                return ++_generation;
            }
        }

        public int CurrentGeneration
        {
            get
            {
                lock (SpatialStudyLifetime.Sync)
                {
                    return _generation;
                }
            }
        }

        public bool IsCurrent(int generation)
        {
            lock (SpatialStudyLifetime.Sync)
            {
                return _generation == generation;
            }
        }

        // The one effective baseline for this solve. The candidate is established
        // only while the solve is current and the study is open; a superseded or
        // closed solve reads the established value without writing, so the mesh
        // and the sampler always agree on one baseline.
        public double ResolveBaseline(SpatialContext2D spatialContext, int generation, double candidateBaseline)
        {
            lock (SpatialStudyLifetime.Sync)
            {
                if (_generation != generation || !SpatialStudyLifetime.IsOpen(spatialContext.StudyId))
                {
                    return SpatialElevationBaselineCache.TryGet(spatialContext, out var existing) ? existing : candidateBaseline;
                }

                return SpatialElevationBaselineCache.ResolveOrStore(spatialContext, candidateBaseline);
            }
        }

        // Publishes the raster with the solve's effective baseline only while the
        // solve is current and the study is open.
        public bool TryStoreTerrain(
            SpatialContext2D spatialContext,
            int generation,
            string sourceSignature,
            string terrainSrs,
            BoundingBox2D boundingBox,
            TerrainRasterData raster,
            double elevationBase)
        {
            lock (SpatialStudyLifetime.Sync)
            {
                if (_generation != generation || !SpatialStudyLifetime.IsOpen(spatialContext.StudyId))
                {
                    return false;
                }

                SpatialTerrainCache.Store(spatialContext, sourceSignature, terrainSrs, boundingBox, raster, elevationBase);
                return true;
            }
        }
    }
}
