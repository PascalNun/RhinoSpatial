using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Rhino.Geometry;
using RhinoSpatial.Core;

namespace RhinoSpatial
{
    public class LoadTerrainComponent : GH_TaskCapableComponent<LoadTerrainComponent.SolveResults>
    {
        private const int InternalGridSize = 512;
        private const int DefaultMaxGridSizeLimit = 2048;
        private static readonly TimeSpan GlobalFallbackTimeout = TimeSpan.FromSeconds(12);

        private readonly WcsClient _wcsClient = new();
        private readonly TerrainAtomLoader _atom = new();
        private readonly GlobalSkadiTerrainClient _globalTerrainClient = new();
        private readonly SpatialSolveGate _solveGate = new();

        // Signature of the request that currently owns publication. Written
        // inside the solve-gate lock in BeginSolve and read inside TryPublish
        // actions, which hold the same lock.
        private string _requestSourceSignature = string.Empty;

        public class SolveResults
        {
            public List<Mesh> TerrainMeshes { get; init; } = new();

            public string Status { get; init; } = string.Empty;

            public GH_RuntimeMessageLevel? MessageLevel { get; init; }
        }

        public LoadTerrainComponent()
            : base("Load Terrain", "Load Terrain",
                "Load an aligned terrain mesh for the shared RhinoSpatial spatial context.",
                "RhinoSpatial", "Sources")
        {
        }

        public override GH_Exposure Exposure => GH_Exposure.tertiary;

        protected override System.Drawing.Bitmap? Icon => IconLoader.Load("RhinoSpatial.Resources.LoadTerrain.png");

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
            pManager.AddTextParameter("Terrain Service URL", "Terrain URL", "Base URL of a terrain WCS or supported ATOM download service, or path to a local GeoTIFF/ASCII Grid/XYZ/CSV DEM. Leave empty to use the built-in quick global terrain fallback for small study areas.", GH_ParamAccess.item);
            pManager.AddTextParameter("Coverage Id", "Coverage", "Optional coverage id. For local text-grid terrain, this can be an EPSG code such as EPSG:25832; otherwise leave empty to use the Spatial Context SRS.", GH_ParamAccess.item, string.Empty);
            pManager.AddTextParameter("Spatial Context", "Spatial Context", "Shared RhinoSpatial spatial context from the Spatial Context component.", GH_ParamAccess.item);

            pManager[0].Optional = true;
            pManager[1].Optional = true;
            pManager[2].Optional = false;
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddMeshParameter("Terrain", "Terrain", "Aligned terrain mesh for the selected spatial context.", GH_ParamAccess.list);
            pManager.AddTextParameter("Status", "Status", "Status or warning information from the terrain loader.", GH_ParamAccess.item);
        }

        protected override void SolveInstance(IGH_DataAccess dataAccess)
        {
            try
            {
                var requestData = RequestTerrainData(dataAccess);
                if (requestData is null)
                {
                    return;
                }

                if (InPreSolve)
                {
                    var generation = BeginSolve(requestData);
                    requestData = requestData with { Generation = generation };
                    var token = CancelToken;
                    var task = Task.Run(() => ComputeWithDeadlineAsync(requestData, token), token);
                    TaskList.Add(task);
                    return;
                }

                if (CancelToken.IsCancellationRequested) return;
                if (!GetSolveResults(dataAccess, out var results))
                {
                    var generation = BeginSolve(requestData);
                    results = ComputeWithDeadlineAsync(requestData with { Generation = generation }, CancelToken).GetAwaiter().GetResult();
                }

                if (CancelToken.IsCancellationRequested) return;
                Message = string.Empty;
                var scale = RhinoSpatialModelUnits.OutputScale(requestData.SpatialContext);
                dataAccess.SetDataList(0, results.TerrainMeshes.Select(mesh => RhinoSpatialModelUnits.Geometry(mesh, scale)));
                dataAccess.SetData(1, results.Status);

                if (!string.IsNullOrWhiteSpace(results.Status) && results.MessageLevel.HasValue)
                {
                    AddRuntimeMessage(results.MessageLevel.Value, results.Status);
                }
            }
            catch (Exception ex)
            {
                var error = ex is AggregateException aggregate ? aggregate.Flatten().InnerExceptions[0] : ex;
                if (CancelToken.IsCancellationRequested || error is OperationCanceledException)
                {
                    Message = "Cancelled";
                    return;
                }
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, error.Message);
                dataAccess.SetData(1, error.Message);
            }
        }

        private RequestData? RequestTerrainData(IGH_DataAccess dataAccess)
        {
            string? serviceUrl = null;
            string? coverageId = null;
            string? spatialContextText = null;

            dataAccess.GetData(0, ref serviceUrl);
            dataAccess.GetData(1, ref coverageId);
            dataAccess.GetData(2, ref spatialContextText);

            if (!RhinoSpatialInputParser.TryGetRequiredSpatialContext(spatialContextText, out var spatialContext, out var spatialContextError))
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, spatialContextError);
                return null;
            }

            return new RequestData(
                RhinoSpatialSourceFallbacks.ResolveTerrainSources(serviceUrl, coverageId),
                spatialContext);
        }

        private int BeginSolve(RequestData requestData)
        {
            var sourceSignature = string.Join("\n", requestData.Sources.Select(source => source.BaseUrl + "|" + source.CoverageId));
            // Advance the generation first, then evict, both under the gate
            // lock: an in-flight solve is stale before any cache state changes,
            // and no publish can interleave between the two steps. Eviction
            // compares the stored entry's signature, so revisiting an earlier
            // area after a survey switch cannot revive the old raster. The
            // shared elevation baseline stays untouched to keep local Z stable.
            lock (SpatialStudyLifetime.Sync)
            {
                var generation = _solveGate.BeginSolve();
                _requestSourceSignature = sourceSignature;
                SpatialTerrainCache.RemoveIfSourceChanged(requestData.SpatialContext, sourceSignature);
                return generation;
            }
        }

        private async Task<SolveResults> ComputeWithDeadlineAsync(RequestData requestData, CancellationToken caller)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(caller);
            deadline.CancelAfter(TimeSpan.FromMinutes(2));
            try
            {
                var result = await ComputeAsync(requestData, deadline.Token).ConfigureAwait(false);
                deadline.Token.ThrowIfCancellationRequested();
                return result;
            }
            catch (OperationCanceledException ex) when (!caller.IsCancellationRequested)
            { throw new TimeoutException("Terrain loading exceeded its two-minute operation limit.", ex); }
        }

        private async Task<SolveResults> ComputeAsync(RequestData requestData, CancellationToken cancellationToken)
        {
            var failures = new List<string>();
            foreach (var source in requestData.Sources)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    return await ComputeForSourceAsync(source, requestData.SpatialContext, requestData.Generation, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not ServiceLimitException)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    failures.Add($"{source.DisplayName}: {ex.Message}");
                }
            }

            return new SolveResults
            {
                TerrainMeshes = new List<Mesh>(),
                Status = failures.Count == 0
                    ? "No terrain source was available."
                    : $"No terrain source could load the selected area. {string.Join(" ", failures)}",
                MessageLevel = GH_RuntimeMessageLevel.Error
            };
        }

        private async Task<SolveResults> ComputeForSourceAsync(
            ResolvedTerrainSource source,
            SpatialContext2D spatialContext,
            int generation,
            CancellationToken cancellationToken)
        {
            if (CogReader.LooksLike(source.BaseUrl))
            {
                var remote = await new CogReader().ReadTerrainAsync(source.BaseUrl, spatialContext, cancellationToken).ConfigureAwait(false);
                var raster = remote.Raster; var bounds = raster.GeoTransform!.Bounds(raster.Width, raster.Height);
                var data = StageTerrainMesh(raster, bounds, spatialContext, out var candidateBase, cancellationToken);
                var missingNote = BuildMissingElevationNote(raster, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                var baseline = _solveGate.CommitTerrain(spatialContext, generation, _requestSourceSignature, raster.SrsName, bounds, raster, candidateBase, cancellationToken);
                var mesh = MaterializeTerrainMesh(data, candidateBase - baseline);
                return new SolveResults
                {
                    TerrainMeshes = new List<Mesh> { mesh },
                    Status = $"Loaded remote COG DEM window {raster.Width}×{raster.Height} ({raster.SrsName}), {remote.RangeRequests} range request(s), {remote.TransferredBytes:N0} bytes transferred. " + BuildTerrainAlignmentNote(spatialContext.UseAbsoluteCoordinates) + missingNote,
                    MessageLevel = GH_RuntimeMessageLevel.Remark
                };
            }

            if (source.Kind == TerrainSourceKind.GlobalSkadiTiles)
            {
                return await ComputeGlobalTerrainFallbackAsync(source, spatialContext, generation, cancellationToken);
            }

            if (source.Kind == TerrainSourceKind.LocalGeoTiffDem)
            {
                return ComputeLocalGeoTiffTerrain(source, spatialContext, generation, cancellationToken);
            }

            if (source.Kind == TerrainSourceKind.LocalTextGridDem)
            {
                return ComputeLocalTextGridTerrain(source, spatialContext, generation, cancellationToken);
            }

            if (!System.Text.RegularExpressions.Regex.IsMatch(source.BaseUrl, @"[?&]service=wcs(?:&|$)", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            {
                var progressActive = 1;
                TerrainAtomResult? atom;
                try
                {
                    atom = await _atom.TryLoadAsync(source.BaseUrl, spatialContext, progress =>
                        Eto.Forms.Application.Instance.AsyncInvoke(() =>
                        {
                            if (System.Threading.Volatile.Read(ref progressActive) != 0 && !cancellationToken.IsCancellationRequested && OnPingDocument() is not null)
                            { Message = progress; OnDisplayExpired(false); }
                        }), cancellationToken).ConfigureAwait(false);
                }
                finally { System.Threading.Volatile.Write(ref progressActive, 0); }
                if (atom is not null)
                {
                    var data = StageTerrainMesh(atom.Raster, atom.Bounds, spatialContext, out var candidateBase, cancellationToken);
                    var missingNote = BuildMissingElevationNote(atom.Raster, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    var baseline = _solveGate.CommitTerrain(spatialContext, generation, _requestSourceSignature, atom.Raster.SrsName, atom.Bounds, atom.Raster, candidateBase, cancellationToken);
                    var terrain = MaterializeTerrainMesh(data, candidateBase - baseline);
                    return new SolveResults
                    {
                        TerrainMeshes = new List<Mesh> { terrain },
                        Status = atom.Status + " " + BuildTerrainAlignmentNote(spatialContext.UseAbsoluteCoordinates) + missingNote,
                        MessageLevel = GH_RuntimeMessageLevel.Remark
                    };
                }
            }

            try
            {
                var capabilities = await _wcsClient.LoadCapabilitiesAsync(source.BaseUrl, cancellationToken);

                var coverageId = source.CoverageId;
                if (!capabilities.Coverages.Exists(coverage => coverage.CoverageId.Equals(coverageId, StringComparison.OrdinalIgnoreCase)))
                {
                    if (capabilities.Coverages.Count > 0)
                    {
                        coverageId = capabilities.Coverages[0].CoverageId;
                    }
                }

                var options = new WcsRequestOptions
                {
                    BaseUrl = source.BaseUrl,
                    CoverageId = coverageId,
                    Version = string.IsNullOrWhiteSpace(capabilities.ServiceVersion) ? "2.0.1" : capabilities.ServiceVersion,
                    Format = "image/tiff"
                };

                if (!string.IsNullOrWhiteSpace(capabilities.GetCoverageUrl))
                {
                    options.GetCoverageBaseUrl = capabilities.GetCoverageUrl;
                }

                if (!string.IsNullOrWhiteSpace(capabilities.DescribeCoverageUrl))
                {
                    options.DescribeCoverageBaseUrl = capabilities.DescribeCoverageUrl;
                }

                var description = await _wcsClient.LoadCoverageDescriptionAsync(options, cancellationToken);

                var requestBoundingBox = ResolveRequestedBoundingBox(spatialContext, description);

                options.SrsName = description.NativeSrs;
                options.AxisXLabel = description.AxisXLabel;
                options.AxisYLabel = description.AxisYLabel;
                options.BoundingBox = requestBoundingBox;

                var coverage = await _wcsClient.DownloadCoverageAsync(options, cancellationToken);

                var data = StageTerrainMesh(
                    coverage.Raster,
                    requestBoundingBox,
                    spatialContext,
                    out var candidateBase, cancellationToken);
                var status = BuildStatusMessage(coverageId, spatialContext.UseAbsoluteCoordinates, coverage.UsedCachedFile)
                    + BuildMissingElevationNote(coverage.Raster, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                var elevationBase = _solveGate.CommitTerrain(spatialContext, generation, _requestSourceSignature,
                    description.NativeSrs,
                    requestBoundingBox,
                    coverage.Raster,
                    candidateBase,
                    cancellationToken);
                var mesh = MaterializeTerrainMesh(data, candidateBase - elevationBase);

                return new SolveResults
                {
                    TerrainMeshes = new List<Mesh> { mesh },
                    Status = $"{source.CreateStatusPrefix()}{status}"
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not ServiceLimitException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new InvalidOperationException(ex.Message, ex);
            }
        }

        private SolveResults ComputeLocalGeoTiffTerrain(
            ResolvedTerrainSource source,
            SpatialContext2D spatialContext,
            int generation,
            CancellationToken cancellationToken)
        {
            if (!File.Exists(source.BaseUrl))
            {
                throw new InvalidOperationException($"Local terrain GeoTIFF was not found: {source.BaseUrl}");
            }

            var rasterInfo = GeoTiffReader.ReadImageInfo(source.BaseUrl);
            var coverageId = string.IsNullOrWhiteSpace(source.CoverageId)
                ? Path.GetFileNameWithoutExtension(source.BaseUrl)
                : source.CoverageId;

            // Reject non-overlapping files from their metadata before decoding
            // any elevation samples.
            if (RhinoSpatialContextTools.TryResolveBoundingBoxForSrs(
                    spatialContext,
                    rasterInfo.SrsName,
                    out var contextBoundsInRasterSrs,
                    out _) &&
                !RhinoSpatialContextTools.DoBoundingBoxesIntersect(rasterInfo.BoundingBox, contextBoundsInRasterSrs))
            {
                return new SolveResults
                {
                    TerrainMeshes = new List<Mesh>(),
                    Status = $"Loaded local terrain GeoTIFF '{Path.GetFileName(source.BaseUrl)}' ({rasterInfo.Width}x{rasterInfo.Height}, {rasterInfo.SrsName}), but it does not overlap the selected Spatial Context area.",
                    MessageLevel = GH_RuntimeMessageLevel.Warning
                };
            }

            var raster = TerrainRasterReader.ReadRaster(source.BaseUrl, coverageId, rasterInfo.SrsName, cancellationToken);

            var data = StageTerrainMesh(raster, rasterInfo.BoundingBox, spatialContext, out var candidateBase, cancellationToken);
            var missingNote = BuildMissingElevationNote(raster, cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            var elevationBase = _solveGate.CommitTerrain(spatialContext, generation, _requestSourceSignature,
                rasterInfo.SrsName,
                rasterInfo.BoundingBox,
                raster,
                candidateBase,
                cancellationToken);
            var mesh = MaterializeTerrainMesh(data, candidateBase - elevationBase);

            return new SolveResults
            {
                TerrainMeshes = new List<Mesh> { mesh },
                Status = $"{source.CreateStatusPrefix()}Loaded local terrain GeoTIFF '{Path.GetFileName(source.BaseUrl)}' ({rasterInfo.Width}x{rasterInfo.Height}, {rasterInfo.SrsName}) {BuildTerrainAlignmentNote(spatialContext.UseAbsoluteCoordinates)}{missingNote}",
                MessageLevel = GH_RuntimeMessageLevel.Remark
            };
        }

        private SolveResults ComputeLocalTextGridTerrain(
            ResolvedTerrainSource source,
            SpatialContext2D spatialContext,
            int generation,
            CancellationToken cancellationToken)
        {
            if (!File.Exists(source.BaseUrl))
            {
                throw new InvalidOperationException($"Local terrain text grid was not found: {source.BaseUrl}");
            }

            var sourceSrs = !string.IsNullOrWhiteSpace(source.CoverageId) &&
                            source.CoverageId.Contains("EPSG", StringComparison.OrdinalIgnoreCase)
                ? source.CoverageId
                : spatialContext.ResolvedSrs;
            var coverageId = !string.IsNullOrWhiteSpace(source.CoverageId) &&
                             !source.CoverageId.Contains("EPSG", StringComparison.OrdinalIgnoreCase)
                ? source.CoverageId
                : Path.GetFileNameWithoutExtension(source.BaseUrl);
            var readResult = TerrainTextGridReader.ReadRaster(source.BaseUrl, coverageId, sourceSrs);

            if (RhinoSpatialContextTools.TryResolveBoundingBoxForSrs(
                    spatialContext,
                    readResult.SourceSrs,
                    out var contextBoundsInRasterSrs,
                    out _) &&
                !RhinoSpatialContextTools.DoBoundingBoxesIntersect(readResult.BoundingBox, contextBoundsInRasterSrs))
            {
                return new SolveResults
                {
                    TerrainMeshes = new List<Mesh>(),
                    Status = $"Loaded local terrain {readResult.FormatLabel} '{Path.GetFileName(source.BaseUrl)}' ({readResult.Raster.Width}x{readResult.Raster.Height}, {readResult.SourceSrs}), but it does not overlap the selected Spatial Context area.",
                    MessageLevel = GH_RuntimeMessageLevel.Warning
                };
            }

            var data = StageTerrainMesh(readResult.Raster, readResult.BoundingBox, spatialContext, out var candidateBase, cancellationToken);
            var missingNote = BuildMissingElevationNote(readResult.Raster, cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            var elevationBase = _solveGate.CommitTerrain(spatialContext, generation, _requestSourceSignature,
                readResult.SourceSrs,
                readResult.BoundingBox,
                readResult.Raster,
                candidateBase,
                cancellationToken);
            var mesh = MaterializeTerrainMesh(data, candidateBase - elevationBase);

            return new SolveResults
            {
                TerrainMeshes = new List<Mesh> { mesh },
                Status = $"{source.CreateStatusPrefix()}Loaded local terrain {readResult.FormatLabel} '{Path.GetFileName(source.BaseUrl)}' ({readResult.Raster.Width}x{readResult.Raster.Height}, {readResult.SourceSrs}) {BuildTerrainAlignmentNote(spatialContext.UseAbsoluteCoordinates)}{missingNote}",
                MessageLevel = GH_RuntimeMessageLevel.Remark
            };
        }

        private async Task<SolveResults> ComputeGlobalTerrainFallbackAsync(
            ResolvedTerrainSource source,
            SpatialContext2D spatialContext,
            int generation,
            CancellationToken cancellationToken)
        {
            if (spatialContext.Wgs84BoundingBox is null)
            {
                throw new InvalidOperationException("The global terrain fallback needs a WGS84 bounding box from the Spatial Context.");
            }

            TerrainRasterData raster;
            try
            {
                raster = await _globalTerrainClient
                    .LoadAsync(
                        spatialContext.Wgs84BoundingBox,
                        timeout: GlobalFallbackTimeout,
                        cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new InvalidOperationException(
                    "The built-in global terrain fallback timed out after 12 seconds. "
                    + "Use a smaller Spatial Context or connect an explicit terrain source.",
                    ex);
            }

            var validElevationCount = CountValidElevations(raster, cancellationToken);
            if (validElevationCount < 4)
            {
                throw new InvalidOperationException(
                    "The built-in global terrain fallback did not return enough usable elevation samples for this Spatial Context. "
                    + "Connect an explicit terrain source for this area.");
            }

            var data = StageTerrainMesh(
                raster,
                spatialContext.Wgs84BoundingBox,
                spatialContext,
                out var candidateBase, cancellationToken);
            var status = BuildStatusMessage(raster.CoverageId, spatialContext.UseAbsoluteCoordinates, false)
                + BuildMissingElevationNote(raster, cancellationToken)
                + " The built-in fallback is intended for quick context; use explicit terrain for project-grade elevation.";
            cancellationToken.ThrowIfCancellationRequested();
            var elevationBase = _solveGate.CommitTerrain(spatialContext, generation, _requestSourceSignature,
                raster.SrsName,
                spatialContext.Wgs84BoundingBox,
                raster,
                candidateBase,
                cancellationToken);
            var mesh = MaterializeTerrainMesh(data, candidateBase - elevationBase);

            return new SolveResults
            {
                TerrainMeshes = new List<Mesh> { mesh },
                Status = $"{source.CreateStatusPrefix()}{status}"
            };
        }

        private static string BuildStatusMessage(string coverageId, bool useAbsoluteCoordinates, bool usedCachedFile)
        {
            var actionPrefix = usedCachedFile ? "Using cached terrain raster" : "Loaded terrain coverage";
            if (string.IsNullOrWhiteSpace(coverageId))
            {
                return actionPrefix + ".";
            }

            var alignmentNote = BuildTerrainAlignmentNote(useAbsoluteCoordinates);

            return $"{actionPrefix}: {coverageId} {alignmentNote}";
        }

        private static string BuildTerrainAlignmentNote(bool useAbsoluteCoordinates)
        {
            return useAbsoluteCoordinates
                ? "with absolute elevation."
                : "aligned to the shared local terrain/building elevation baseline.";
        }

        private static string BuildMissingElevationNote(TerrainRasterData raster, CancellationToken cancellationToken)
        {
            var missing = raster.Elevations.Length - CountValidElevations(raster, cancellationToken);
            return missing == 0
                ? string.Empty
                : $" The source contains {missing} missing elevation sample(s); affected areas are left open in the terrain surface.";
        }

        private static BoundingBox2D ResolveRequestedBoundingBox(
            SpatialContext2D spatialContext,
            WcsCoverageDescription description)
        {
            if (RhinoSpatialContextTools.TryResolveBoundingBoxForSrs(spatialContext, description.NativeSrs, out var bbox, out _))
            {
                return ClampBoundingBox(bbox, description.NativeBoundingBox);
            }

            throw new InvalidOperationException($"Cannot resolve the selected area in terrain coordinate system '{description.NativeSrs}'.");
        }

        private static BoundingBox2D ClampBoundingBox(BoundingBox2D requested, BoundingBox2D nativeBounds)
        {
            var minX = Math.Max(requested.MinX, nativeBounds.MinX);
            var minY = Math.Max(requested.MinY, nativeBounds.MinY);
            var maxX = Math.Min(requested.MaxX, nativeBounds.MaxX);
            var maxY = Math.Min(requested.MaxY, nativeBounds.MaxY);

            if (maxX <= minX || maxY <= minY)
            {
                throw new InvalidOperationException("The terrain coverage does not overlap the selected Spatial Context area.");
            }

            return new BoundingBox2D(minX, minY, maxX, maxY);
        }

        // Stages the mesh data against the raster's own lowest sample without
        // publishing anything. The shared baseline is resolved and the raster
        // committed only when the solve completes successfully (CommitTerrain),
        // so a cancelled, superseded or closing solve leaves no shared state.
        private TerrainMeshData StageTerrainMesh(
            TerrainRasterData raster,
            BoundingBox2D sampleBounds,
            SpatialContext2D spatialContext,
            out double candidateBase,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            candidateBase = spatialContext.UseAbsoluteCoordinates ? 0.0 : ResolveElevationBase(raster, cancellationToken);
            return TerrainMeshBuilder.Build(
                raster,
                sampleBounds,
                spatialContext,
                Math.Clamp(InternalGridSize, 64, DefaultMaxGridSizeLimit),
                candidateBase, cancellationToken);
        }

        private static Mesh MaterializeTerrainMesh(TerrainMeshData data, double elevationAdjustment)
        {
            var mesh = new Mesh();
            foreach (var vertex in data.Vertices)
            {
                mesh.Vertices.Add(vertex.X, vertex.Y, vertex.Z + elevationAdjustment);
            }

            foreach (var face in data.Faces)
            {
                mesh.Faces.AddFace(face.A, face.B, face.C, face.D);
            }

            mesh.Vertices.CullUnused();
            mesh.Normals.ComputeNormals();
            mesh.Compact();
            return mesh;
        }

        private static double ResolveElevationBase(TerrainRasterData raster, CancellationToken cancellationToken)
        {
            var minZ = double.PositiveInfinity;

            var index = 0;
            foreach (var elevation in raster.Elevations)
            {
                if ((index++ & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (TerrainMeshBuilder.IsNoData(raster, elevation))
                {
                    continue;
                }

                if (elevation < minZ)
                {
                    minZ = elevation;
                }
            }

            if (double.IsInfinity(minZ))
            {
                throw new InvalidOperationException("The terrain raster contains no usable elevation samples.");
            }

            return minZ;
        }

        private static int CountValidElevations(TerrainRasterData raster, CancellationToken cancellationToken)
        {
            var validCount = 0;
            var index = 0;
            foreach (var elevation in raster.Elevations)
            {
                if ((index++ & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (TerrainMeshBuilder.IsNoData(raster, elevation))
                {
                    continue;
                }

                validCount++;
            }

            return validCount;
        }

        private record RequestData(IReadOnlyList<ResolvedTerrainSource> Sources, SpatialContext2D SpatialContext, int Generation = 0);

        public override Guid ComponentGuid => new Guid("e6941d59-50c0-46f4-96fa-9546a0f54f9d");
    }
}
