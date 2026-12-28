using System.Threading;

namespace RhinoSpatial
{
    /// <summary>
    /// Marks solves of one component so a superseded or cancelled solve cannot
    /// publish into shared caches after a newer solve has started.
    /// </summary>
    internal sealed class SpatialSolveGate
    {
        private int _generation;

        public int BeginSolve()
        {
            return Interlocked.Increment(ref _generation);
        }

        public int CurrentGeneration => Volatile.Read(ref _generation);

        public bool IsCurrent(int generation)
        {
            return Volatile.Read(ref _generation) == generation;
        }
    }
}
