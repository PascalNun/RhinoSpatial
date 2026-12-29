using System.Threading;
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

        // Commits a staged terrain solve: the shared elevation baseline is
        // resolved and the raster is stored only while the solve is current,
        // the study is live and the request is not cancelled, all under one
        // boundary hold. Returns the effective baseline for the staged mesh;
        // a refused solve reads the established value without writing, so its
        // mesh still agrees with any sampler that reads the cache.
        public double CommitTerrain(
            SpatialContext2D spatialContext,
            int generation,
            string sourceSignature,
            string terrainSrs,
            BoundingBox2D boundingBox,
            TerrainRasterData raster,
            double candidateBaseline,
            CancellationToken cancellationToken)
        {
            lock (SpatialStudyLifetime.Sync)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (_generation != generation || !SpatialStudyLifetime.IsOpen(spatialContext.StudyId))
                {
                    return spatialContext.UseAbsoluteCoordinates
                        ? 0.0
                        : SpatialElevationBaselineCache.TryGet(spatialContext, out var existing) ? existing : candidateBaseline;
                }

                if (spatialContext.UseAbsoluteCoordinates)
                {
                    SpatialTerrainCache.Store(spatialContext, sourceSignature, terrainSrs, boundingBox, raster, 0.0);
                    return 0.0;
                }

                var effectiveBaseline = SpatialElevationBaselineCache.ResolveOrStore(spatialContext, candidateBaseline);
                SpatialTerrainCache.Store(spatialContext, sourceSignature, terrainSrs, boundingBox, raster, effectiveBaseline);
                return effectiveBaseline;
            }
        }
    }
}
