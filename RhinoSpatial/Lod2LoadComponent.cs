using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GH_IO.Serialization;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;
using Rhino.Geometry;
using RhinoSpatial.Core;

namespace RhinoSpatial
{
    public class Lod2LoadComponent : GH_TaskCapableComponent<Lod2LoadComponent.SolveResults>
    {
        private const double DefaultRequestBufferMeters = 25.0;
        private readonly WfsClient _wfsClient = new();
        private readonly Lod2AtomClient _atomClient = new();
        private readonly BuildingApiClient _buildingApi = new();
        private readonly StacBuildingClient _stac = new();
        private readonly CityJsonFeatureApiClient _cityJsonFeatures = new();
        private readonly SpatialSolveGate _solveGate = new();

        // Component-local lock for slot copy/replace/disposal. Lock order is
        // SpatialStudyLifetime.Sync before _cacheSync; the study boundary is
        // only held for short authority checks, never during Brep copies.
        private readonly object _cacheSync = new();
        private readonly RepeatCacheSlot<LocalRepeatEntry> _repeatCache;

        public class SolveResults
        {
            public GH_Structure<GH_Brep> BrepTree { get; init; } = new();

            public int BuildingCount { get; init; }

            public string Status { get; init; } = string.Empty;

            public GH_RuntimeMessageLevel? MessageLevel { get; init; }
        }

        private sealed class RequestData
        {
            public string Source { get; init; } = string.Empty;

            public string? LayerName { get; init; }

            public SpatialContext2D SpatialContext { get; init; } = null!;

            public Lod2SourceKind SourceKind { get; init; }

            public IReadOnlyList<string>? LocalSourcePaths { get; init; }

            public int SolveGeneration { get; set; }
        }

        private sealed record LocalCityGmlCandidate(
            string DisplayName,
            string SourcePath,
            Func<Stream> OpenRead,
            string SourceSrs,
            BoundingBox2D? SourceBoundingBox,
            long SourceByteLength);

        private sealed record LocalCityGmlSourceFile(
            string DisplayName,
            string SourcePath,
            Func<Stream> OpenRead,
            long ByteLength);

        private sealed class LocalCityGmlTimings
        {
            public TimeSpan CandidateScan { get; set; }

            public TimeSpan ParseAndBuildingFilter { get; set; }

            public TimeSpan BrepOutput { get; set; }
        }

        private sealed class Lod2OutputData
        {
            public GH_Structure<GH_Brep> BrepTree { get; init; } = new();

            public RhinoSpatialLod2OutputBuilder.BuildReport BuildReport { get; init; } = null!;

            public double ElevationBase { get; init; }
        }

        // Everything the local CityGML status message needs except the live
        // timings and the current context, so a repeat hit can rebuild the same
        // diagnostics without reparsing the source.
        private sealed class LocalCityGmlStatusState
        {
            public int BuildingCount { get; init; }

            public string SourceLabel { get; init; } = string.Empty;

            public string SourceSrs { get; init; } = string.Empty;

            public bool UseAbsoluteCoordinates { get; init; }

            public BoundingBox2D RequestBoundingBox { get; init; } = null!;

            public long ParsedByteCount { get; init; }

            public string SourcePath { get; init; } = string.Empty;

            public Lod2SourceKind SourceKind { get; init; }

            public int ScannedFileCount { get; init; }

            public int CandidateFileCount { get; init; }

            public int ParsedFileCount { get; init; }

            public int SkippedByBoundsCount { get; init; }

            public int FailedFileCount { get; init; }

            public IReadOnlyList<string> FailedFileNames { get; init; } = Array.Empty<string>();

            public RhinoSpatialLod2OutputBuilder.BuildReport BuildReport { get; init; } = null!;
        }

        private sealed class LocalCityGmlSolve
        {
            public SolveResults Results { get; init; } = null!;

            public LocalCityGmlStatusState? StatusState { get; init; }

            public double ElevationBase { get; init; }
        }

        // The cache owns its Brep copies; Grasshopper only ever receives
        // independent duplicates, so downstream changes cannot mutate it.
        private sealed class LocalRepeatEntry
        {
            public GH_Structure<GH_Brep> BrepTree { get; init; } = new();

            public LocalCityGmlStatusState StatusState { get; init; } = null!;

            public int BuildingCount { get; init; }

            public GH_RuntimeMessageLevel? MessageLevel { get; init; }
        }

        private enum Lod2SourceKind
        {
            Url,
            File,
            Directory,
            Zip
        }

        private sealed class ResolvedLayer
        {
            public string LayerName { get; init; } = string.Empty;

            public WfsLayerInfo LayerInfo { get; init; } = null!;
        }

        public Lod2LoadComponent()
            : base("Load LoD2 Buildings", "Load LoD2",
                "Load aligned LoD2 building geometry for the shared RhinoSpatial spatial context.",
                "RhinoSpatial", "Sources")
        {
            _repeatCache = new RepeatCacheSlot<LocalRepeatEntry>(_cacheSync);
            NormalizeComponentLayout();
        }

        public override GH_Exposure Exposure => GH_Exposure.quarternary;

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
            pManager.AddTextParameter("LoD2 Source", "LoD2 Source", "LoD2 WFS, building OGC API, STAC collection or ATOM service URL, local CityGML/GML/XML/CityJSON file, folder, or ZIP archive. If left empty, RhinoSpatial will try to inherit a WFS URL from the connected Layer input.", GH_ParamAccess.item);
            pManager.AddTextParameter("Layer", "Layer", "Optional WFS layer name, building API/STAC collection ID, or output label for ATOM/local sources.", GH_ParamAccess.item, string.Empty);
            pManager.AddTextParameter("Spatial Context", "Spatial Context", "Shared RhinoSpatial study area used to select, filter and align LoD2 buildings.", GH_ParamAccess.item);

            pManager[0].Optional = true;
            pManager[1].Optional = true;
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddBrepParameter("Buildings", "Buildings", "LoD2 building Breps grouped by layer and building.", GH_ParamAccess.tree);
            pManager.AddTextParameter("Status", "Status", "Status and diagnostic information from the LoD2 loader.", GH_ParamAccess.item);
        }

        public override void AddedToDocument(GH_Document document)
        {
            base.AddedToDocument(document);
            NormalizeComponentLayout();
        }

        public override void RemovedFromDocument(GH_Document document)
        {
            // Invalidate in-flight solves before releasing the entry, so a late
            // completion cannot publish after its authority ended.
            _solveGate.BeginSolve();
            var removed = _repeatCache.Clear();
            if (removed is not null)
            {
                DisposeBrepTree(removed.BrepTree);
            }

            base.RemovedFromDocument(document);
        }

        public override bool Read(GH_IReader reader)
        {
            var result = base.Read(reader);
            NormalizeComponentLayout();
            return result;
        }

        protected override void SolveInstance(IGH_DataAccess dataAccess)
        {
            try
            {
                if (!TryGetRequestData(dataAccess, out var requestData))
                {
                    return;
                }

                if (InPreSolve)
                {
                    // The generation begins on the solution thread when the
                    // request starts, so a superseded request invalidates any
                    // in-flight store before the background solve publishes.
                    requestData.SolveGeneration = _solveGate.BeginSolve();
                    var cancellationToken = CancelToken;
                    Task<SolveResults> task = Task.Run(() => ComputeSafe(requestData, cancellationToken), cancellationToken);
                    TaskList.Add(task);
                    return;
                }

                if (CancelToken.IsCancellationRequested) return;
                if (!GetSolveResults(dataAccess, out SolveResults result))
                {
                    requestData.SolveGeneration = _solveGate.BeginSolve();
                    result = ComputeSafe(requestData, CancelToken);
                }

                if (CancelToken.IsCancellationRequested) return;
                Message = null;

                if (!string.IsNullOrWhiteSpace(result.Status) && result.MessageLevel.HasValue)
                {
                    AddRuntimeMessage(result.MessageLevel.Value, result.Status);
                }

                dataAccess.SetDataTree(0, RhinoSpatialModelUnits.Tree(result.BrepTree, RhinoSpatialModelUnits.OutputScale(requestData.SpatialContext)));
                dataAccess.SetData(1, result.Status);
            }
            catch (Exception ex)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, ex.Message);
            }
        }

        protected override System.Drawing.Bitmap? Icon => IconLoader.Load("RhinoSpatial.Resources.LoadLod2.png");

        public override Guid ComponentGuid => new Guid("0f8c618c-0b9e-4a90-9acb-6835bea721bb");

        private bool TryGetRequestData(IGH_DataAccess dataAccess, out RequestData requestData)
        {
            requestData = new RequestData();

            string? source = null;
            string? layerName = null;
            string? spatialContextText = null;

            dataAccess.GetData(0, ref source);
            dataAccess.GetData(1, ref layerName);
            dataAccess.GetData(2, ref spatialContextText);

            if (string.IsNullOrWhiteSpace(source))
            {
                WfsLayerInputResolver.TryResolveBaseUrlFromLayerInput(Params.Input[1], out var resolvedBaseUrl);
                if (!string.IsNullOrWhiteSpace(resolvedBaseUrl))
                {
                    source = resolvedBaseUrl;
                }
            }

            if (string.IsNullOrWhiteSpace(source))
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "LoD2 Source is required. Connect a LoD2 WFS or ATOM URL, local CityGML/GML/XML file, folder, ZIP archive, or a layer input that carries a service URL.");
                return false;
            }

            var trimmedSource = source.Trim();
            if (!IsUrlSource(trimmedSource) && !File.Exists(trimmedSource) && !Directory.Exists(trimmedSource))
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, $"LoD2 Source was not found as a local file or folder: {trimmedSource}");
                return false;
            }

            var sourceKind = ResolveSourceKind(trimmedSource);

            if (!RhinoSpatialInputParser.TryGetRequiredSpatialContext(spatialContextText, out var spatialContext, out var spatialContextError))
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, spatialContextError);
                return false;
            }

            requestData = new RequestData
            {
                Source = trimmedSource,
                LayerName = string.IsNullOrWhiteSpace(layerName) ? null : RhinoSpatialInputParser.ParseLayerName(layerName),
                SpatialContext = spatialContext,
                SourceKind = sourceKind
            };

            return true;
        }

        private SolveResults Compute(RequestData requestData, CancellationToken cancellationToken)
        {
            if (requestData.SourceKind != Lod2SourceKind.Url)
            {
                if (LocalSourceContainsCityJson(requestData.Source, requestData.SourceKind))
                {
                    return ComputeLocalCityJsonSource(requestData, cancellationToken);
                }

                return ComputeLocalCityGmlSource(requestData, cancellationToken);
            }

            if (new[] { ".zip", ".gmz", ".cityjson", ".json", ".jsonl", ".gml", ".citygml", ".xml" }
                .Contains(Path.GetExtension(new Uri(requestData.Source).AbsolutePath), StringComparer.OrdinalIgnoreCase) &&
                !System.Text.RegularExpressions.Regex.IsMatch(requestData.Source, @"[?&]service=wfs(?:&|$)", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            {
                var tile = new Lod2AtomLink(new Uri(requestData.Source), "Building download", "", null);
                var downloaded = _atomClient.DownloadFileAsync(tile, cancellationToken).GetAwaiter().GetResult();
                return ComputeDownloadedBuildings(requestData, new[] { downloaded }, cancellationToken);
            }

            // Explicit WFS URLs retain their existing request path without an extra discovery GET.
            if (!System.Text.RegularExpressions.Regex.IsMatch(requestData.Source, @"[?&]service=wfs(?:&|$)", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            {
                var selection = _atomClient.TrySelectAsync(requestData.Source, requestData.SpatialContext, cancellationToken).GetAwaiter().GetResult();
                if (selection is not null)
                    return ComputeAtomSource(requestData, selection, cancellationToken);
                var stac = ComputeStacSource(requestData, cancellationToken);
                if (stac is not null) return stac;
                var collections = _buildingApi.TryDiscoverAsync(requestData.Source, cancellationToken).GetAwaiter().GetResult();
                if (collections is { Count: > 0 }) return ComputeBuildingApi(requestData, collections, cancellationToken);
                var wrapped = WithBuildingProgress(progress => _cityJsonFeatures.TryLoadAsync(requestData.Source, requestData.LayerName, requestData.SpatialContext, progress, cancellationToken).GetAwaiter().GetResult(), cancellationToken);
                if (wrapped is not null) return BuildApiResult(requestData, wrapped, cancellationToken);
                if (collections is not null) return ComputeBuildingApi(requestData, collections, cancellationToken);
            }

            var capabilities = _wfsClient.LoadCapabilitiesAsync(requestData.Source, cancellationToken).GetAwaiter().GetResult();
            var resolvedLayer = ResolveLayer(capabilities, requestData.LayerName);
            var requestSrs = ResolveRequestSrs(resolvedLayer.LayerInfo, requestData.SpatialContext);

            if (!RhinoSpatialContextTools.TryResolveBoundingBoxForSrs(
                    requestData.SpatialContext,
                    requestSrs,
                    out var requestBoundingBox,
                    out var placementOrigin))
            {
                var availableSrs = requestData.SpatialContext.BoundingBoxesBySrs.Count == 0
                    ? "none"
                    : string.Join(", ", requestData.SpatialContext.BoundingBoxesBySrs.Keys.OrderBy(key => key));

                return new SolveResults
                {
                    Status = $"The Spatial Context does not include a bounding box for '{requestSrs}'. Available SRS values: {availableSrs}. Open the Spatial Context map helper and draw a rectangle again.",
                    MessageLevel = GH_RuntimeMessageLevel.Error
                };
            }

            var requestOptions = new WfsRequestOptions
            {
                BaseUrl = requestData.Source,
                TypeName = resolvedLayer.LayerName,
                MaxFeatures = 0,
                Version = "2.0.0",
                SrsName = requestSrs,
                OutputFormat = "application/gml+xml; version=3.2",
                BoundingBox = CreateBufferedBoundingBox(requestBoundingBox, requestSrs, DefaultRequestBufferMeters)
            };

            var response = _wfsClient.LoadFeatureResponseAsync(requestOptions, cancellationToken).GetAwaiter().GetResult();
            var returnedBuildings = Lod2GmlReader.ReadBuildings(response.ResponseText, resolvedLayer.LayerName, null, cancellationToken);
            var buildings = Lod2Selection.Select(returnedBuildings, requestBoundingBox);
            var outputData = BuildLod2Output(
                requestData,
                buildings,
                new[] { resolvedLayer.LayerName },
                requestSrs,
                cancellationToken);

            return new SolveResults
            {
                BrepTree = outputData.BrepTree,
                BuildingCount = buildings.Count,
                Status = BuildStatusMessage(
                    buildings.Count,
                    resolvedLayer.LayerName,
                    requestSrs,
                    requestData.SpatialContext.UseAbsoluteCoordinates,
                    requestData.SpatialContext,
                    requestBoundingBox,
                    requestOptions.BoundingBox,
                    DefaultRequestBufferMeters,
                    returnedBuildings.Count,
                    response.ResponseText.Length,
                    response.StatusNote,
                    outputData.BuildReport),
                MessageLevel = buildings.Count == 0
                    ? GH_RuntimeMessageLevel.Warning
                    : HasLod2BuildWarnings(outputData.BuildReport)
                        ? GH_RuntimeMessageLevel.Remark
                    : string.IsNullOrWhiteSpace(response.StatusNote)
                        ? null
                        : GH_RuntimeMessageLevel.Remark
            };
        }

        private SolveResults ComputeBuildingApi(RequestData request, IReadOnlyList<BuildingApiCollection> collections, CancellationToken token)
        {
            var active = 1;
            BuildingApiResult result;
            try
            {
                result = _buildingApi.LoadAsync(request.Source, request.LayerName, request.SpatialContext, text =>
                    Eto.Forms.Application.Instance?.AsyncInvoke(() =>
                    {
                        if (Volatile.Read(ref active) != 0 && !token.IsCancellationRequested && OnPingDocument() is not null)
                        { Message = text; OnDisplayExpired(false); }
                    }), token, collections).GetAwaiter().GetResult();
            }
            finally { Volatile.Write(ref active, 0); }
            return BuildApiResult(request, result, token);
        }

        private SolveResults BuildApiResult(RequestData request, BuildingApiResult result, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var buildings = Lod2Selection.Select(result.Buildings, request.SpatialContext.RequestBoundingBox);
            var output = BuildLod2Output(request, buildings, new[] { result.CollectionId }, request.SpatialContext.ResolvedSrs, token);
            token.ThrowIfCancellationRequested();
            return new SolveResults
            {
                BrepTree = output.BrepTree, BuildingCount = buildings.Count,
                Status = result.Status + $" Created {output.BuildReport.OutputBrepCount} Brep object(s) for the selected building parts." + FormatConversionReport(output.BuildReport),
                MessageLevel = buildings.Count == 0 ? GH_RuntimeMessageLevel.Warning : HasLod2BuildWarnings(output.BuildReport) ? GH_RuntimeMessageLevel.Remark : null
            };
        }

        private T WithBuildingProgress<T>(Func<Action<string>, T> load, CancellationToken token)
        {
            var active = 1;
            try
            {
                return load(text => Eto.Forms.Application.Instance?.AsyncInvoke(() =>
                {
                    if (Volatile.Read(ref active) != 0 && !token.IsCancellationRequested && OnPingDocument() is not null)
                    { Message = text; OnDisplayExpired(false); }
                }));
            }
            finally { Volatile.Write(ref active, 0); }
        }

        private SolveResults? ComputeStacSource(RequestData request, CancellationToken token)
        {
            var downloaded = WithBuildingProgress(progress => _stac.TryDownloadAsync(request.Source, request.LayerName, request.SpatialContext, progress, token).GetAwaiter().GetResult(), token);
            if (downloaded is null) return null;
            token.ThrowIfCancellationRequested();
            if (downloaded.Files.Count == 0) return new SolveResults { Status = "No STAC building files intersect the selected area.", MessageLevel = GH_RuntimeMessageLevel.Warning };
            var result = ComputeDownloadedBuildings(request, downloaded.Files, token);
            token.ThrowIfCancellationRequested();
            return new SolveResults
            {
                BrepTree = result.BrepTree, BuildingCount = result.BuildingCount, MessageLevel = result.MessageLevel,
                Status = $"STAC collection {downloaded.Selection.CollectionId}: selected {downloaded.Files.Count} file(s) from {downloaded.Selection.Pages} item page(s); reused {downloaded.Files.Count(f => f.UsedCache)} validated file(s). " + result.Status
            };
        }

        private SolveResults ComputeAtomSource(RequestData requestData, Lod2AtomSelection selection, CancellationToken cancellationToken)
        {
            if (selection.Tiles.Count == 0)
                return new SolveResults
                {
                    Status = $"No ATOM building tiles intersect the Spatial Context. Inspected {selection.FeedCount} feed(s) and {selection.DownloadCount} download entries; no archives downloaded.",
                    MessageLevel = GH_RuntimeMessageLevel.Warning
                };

            var progressActive = 1;
            IReadOnlyList<Lod2AtomCachedTile> downloaded;
            try
            {
                downloaded = _atomClient.DownloadAsync(selection, progress =>
                {
                    // Grasshopper can wait for this task on the UI thread. Queue the
                    // repaint without waiting for that thread to become available.
                    Eto.Forms.Application.Instance.AsyncInvoke(() =>
                    {
                        if (Volatile.Read(ref progressActive) != 0 && !cancellationToken.IsCancellationRequested && OnPingDocument() is not null)
                        {
                            Message = progress;
                            OnDisplayExpired(false);
                        }
                    });
                }, cancellationToken).GetAwaiter().GetResult();
            }
            finally
            {
                Volatile.Write(ref progressActive, 0);
            }
            cancellationToken.ThrowIfCancellationRequested();
            var result = ComputeDownloadedBuildings(requestData, downloaded, cancellationToken);
            var cachedCount = downloaded.Count(tile => tile.UsedCache);
            return new SolveResults
            {
                BrepTree = result.BrepTree,
                BuildingCount = result.BuildingCount,
                MessageLevel = result.MessageLevel,
                Status = $"ATOM selected {selection.Tiles.Count}/{selection.DownloadCount} tile(s) from {selection.FeedCount} feed(s); downloaded {downloaded.Count - cachedCount}, reused {cachedCount} cached archive(s). Tiles: {string.Join(", ", downloaded.Select(tile => Path.GetFileName(tile.Tile.Url.LocalPath)))}. Cache: {Lod2AtomClient.DefaultCacheDirectory}. {result.Status}"
            };
        }

        private SolveResults ComputeDownloadedBuildings(RequestData requestData, IReadOnlyList<Lod2AtomCachedTile> downloads, CancellationToken token)
        {
            var sources = new Dictionary<(bool Json, Lod2SourceKind Kind), List<string>>();
            foreach (var download in downloads)
            {
                var kind = Path.GetExtension(download.FilePath).Equals(".zip", StringComparison.OrdinalIgnoreCase) ? Lod2SourceKind.Zip : Lod2SourceKind.File;
                if (EnumerateLocalSourceFiles(download.FilePath, kind).Any(file =>
                    { using var stream = file.OpenRead(); return Lod2GmlReader.IsCityGmlDocument(stream); })) Add(false);
                if (EnumerateLocalCityJsonSourceFiles(download.FilePath, kind).Any(file => IsCityJsonSourceFile(file))) Add(true);
                void Add(bool json)
                {
                    if (!sources.TryGetValue((json, kind), out var files)) sources[(json, kind)] = files = new List<string>();
                    files.Add(download.FilePath);
                }
            }
            var groups = new List<SolveResults>();
            foreach (var group in sources)
            {
                var local = new RequestData { Source = group.Value[0], SourceKind = group.Key.Kind,
                    LocalSourcePaths = group.Value, SpatialContext = requestData.SpatialContext, LayerName = requestData.LayerName };
                var result = group.Key.Json ? ComputeLocalCityJsonSource(local, token) : ComputeLocalCityGmlSource(local, token);
                if (result.MessageLevel == GH_RuntimeMessageLevel.Error) throw new InvalidDataException(result.Status);
                groups.Add(result);
            }
            if (groups.Count == 0) throw new InvalidDataException("Downloaded source contained no CityGML or CityJSON building documents.");
            if (groups.Count == 1) return groups[0];
            var tree = new GH_Structure<GH_Brep>();
            for (var group = 0; group < groups.Count; group++)
                for (var branch = 0; branch < groups[group].BrepTree.PathCount; branch++)
                    tree.AppendRange(groups[group].BrepTree.Branches[branch],
                        new GH_Path(new[] { group }.Concat(groups[group].BrepTree.Paths[branch].Indices).ToArray()));
            return new SolveResults { BrepTree = tree, BuildingCount = groups.Sum(g => g.BuildingCount),
                Status = string.Join(" ", groups.Select(g => g.Status)), MessageLevel = GH_RuntimeMessageLevel.Remark };
        }

        private static bool IsCityJsonSourceFile(LocalCityGmlSourceFile file)
        {
            using var stream = file.OpenRead();
            return CityJsonReader.IsCityJson(stream);
        }

        // One bounded repeat entry per component serves an unchanged solve of a
        // normal local CityGML file. The key pins the source revision, selection,
        // placement, effective elevation baseline and conversion settings; URL
        // sources never reach this path, so service freshness is unchanged.
        // Folders, archives and downloaded file lists keep the uncached path
        // until their revision coverage is proven.
        private SolveResults ComputeLocalCityGmlSource(RequestData requestData, CancellationToken token)
        {
            if (requestData.SourceKind != Lod2SourceKind.File || requestData.LocalSourcePaths is not null)
            {
                return ComputeLocalCityGmlSourceFresh(requestData, token).Results;
            }

            var keyWatch = Stopwatch.StartNew();
            var revision = TryCreateLocalSourceRevision(requestData, token);
            var baseKey = revision is null
                ? null
                : Lod2RepeatKeys.CreateBaseKey("citygml", requestData.SourceKind.ToString(), requestData.LayerName,
                    revision, Lod2RepeatKeys.CreateContextKey(requestData.SpatialContext));
            if (baseKey is not null && Lod2RepeatKeys.TryResolveLookupBaseline(requestData.SpatialContext, out var lookupBaseline))
            {
                var lookupKey = Lod2RepeatKeys.WithBaseline(baseKey, lookupBaseline);
                keyWatch.Stop();
                LocalRepeatEntry? entry = null;
                GH_Structure<GH_Brep>? reusedTree = null;
                var copyWatch = Stopwatch.StartNew();
                try
                {
                    lock (_cacheSync)
                    {
                        if (_repeatCache.TryGet(lookupKey, out var found) && found is not null)
                        {
                            entry = found;
                            reusedTree = CopyBrepTree(found.BrepTree, token);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception)
                {
                    // A failed copy of the cached tree falls back to a fresh solve.
                    entry = null;
                    reusedTree = null;
                }
                copyWatch.Stop();

                if (entry is not null && reusedTree is not null)
                {
                    var timingsText = $"repeat key {FormatDuration(keyWatch.Elapsed)}, independent result copy {FormatDuration(copyWatch.Elapsed)}";
                    return ReuseLocalRepeatEntry(entry, reusedTree, requestData, timingsText);
                }
            }

            var solve = ComputeLocalCityGmlSourceFresh(requestData, token);
            TryStoreLocalRepeat(requestData, baseKey, revision, solve, token);
            return solve.Results;
        }

        private void TryStoreLocalRepeat(RequestData requestData, string? baseKey, string? revision, LocalCityGmlSolve solve, CancellationToken token)
        {
            if (baseKey is null || revision is null || solve.StatusState is null || token.IsCancellationRequested)
            {
                return;
            }

            // Parse failures and dropped source files are never retained; only
            // deterministic results of fully parsed sources are eligible.
            if (!Lod2RepeatKeys.IsEligibleForReuse(solve.Results.MessageLevel == GH_RuntimeMessageLevel.Error, solve.StatusState.FailedFileCount))
            {
                return;
            }

            GH_Structure<GH_Brep>? cacheCopy = null;
            long memory;
            try
            {
                // A source changed during the solve must not be published under
                // its old revision.
                if (!string.Equals(TryCreateLocalSourceRevision(requestData, token), revision, StringComparison.Ordinal))
                {
                    return;
                }

                cacheCopy = CopyBrepTree(solve.Results.BrepTree, token);
                memory = EstimateBrepMemory(cacheCopy, token);
            }
            catch (Exception)
            {
                // Caching is best-effort: a cancelled or failed re-stamp, copy or
                // estimate must not fail the solve itself, and partial copies are
                // released by CopyBrepTree.
                if (cacheCopy is not null)
                {
                    DisposeBrepTree(cacheCopy);
                }
                return;
            }

            if (!Lod2RepeatKeys.WithinMemoryAdmission(memory))
            {
                DisposeBrepTree(cacheCopy);
                return;
            }

            var entry = new LocalRepeatEntry
            {
                BrepTree = cacheCopy,
                StatusState = solve.StatusState,
                BuildingCount = solve.Results.BuildingCount,
                MessageLevel = solve.Results.MessageLevel
            };
            LocalRepeatEntry? replaced = null;
            var stored = false;
            lock (SpatialStudyLifetime.Sync)
            {
                // Publish only while the study is still open and this solve is
                // still current; the slot takes the component-local lock inside
                // this short lifetime guard.
                var publishAllowed = SpatialStudyLifetime.IsOpen(requestData.SpatialContext.StudyId) &&
                    _solveGate.IsCurrent(requestData.SolveGeneration);
                stored = _repeatCache.Store(Lod2RepeatKeys.WithBaseline(baseKey, solve.ElevationBase),
                    entry, publishAllowed, token, out replaced);
            }

            if (stored)
            {
                if (replaced is not null)
                {
                    DisposeBrepTree(replaced.BrepTree);
                }
            }
            else
            {
                DisposeBrepTree(cacheCopy);
            }
        }

        private LocalCityGmlSolve ComputeLocalCityGmlSourceFresh(RequestData requestData, CancellationToken token)
        {
            var timings = new LocalCityGmlTimings();
            var stopwatch = Stopwatch.StartNew();
            var candidates = LoadLocalCityGmlCandidates(requestData, requestData.SourceKind, token, out var scannedFileCount, out var skippedByBoundsCount);
            timings.CandidateScan = stopwatch.Elapsed;

            if (candidates.Count == 0)
            {
                return new LocalCityGmlSolve
                {
                    Results = new SolveResults
                    {
                        Status = $"No CityGML/GML/XML building files intersecting the current Spatial Context were found in the LoD2 Source. Scanned {scannedFileCount} candidate file(s); skipped {skippedByBoundsCount} outside the Spatial Context using file bounds. Timings: source scan {FormatDuration(timings.CandidateScan)}.",
                        MessageLevel = GH_RuntimeMessageLevel.Warning
                    }
                };
            }

            var candidateSrsValues = candidates
                .Select(candidate => candidate.SourceSrs)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (candidateSrsValues.Count > 1)
            {
                return new LocalCityGmlSolve
                {
                    Results = new SolveResults
                    {
                        Status = $"The local LoD2 source contains files with multiple source SRS values ({string.Join(", ", candidateSrsValues)}). Split the source into matching CRS groups for now.",
                        MessageLevel = GH_RuntimeMessageLevel.Error
                    }
                };
            }

            var sourceSrs = candidateSrsValues[0];

            if (!RhinoSpatialContextTools.TryResolveBoundingBoxForSrs(
                    requestData.SpatialContext,
                    sourceSrs,
                    out var requestBoundingBox,
                    out _))
            {
                var availableSrs = requestData.SpatialContext.BoundingBoxesBySrs.Count == 0
                    ? "none"
                    : string.Join(", ", requestData.SpatialContext.BoundingBoxesBySrs.Keys.OrderBy(key => key));

                return new LocalCityGmlSolve
                {
                    Results = new SolveResults
                    {
                        Status = $"The Spatial Context does not include a bounding box for the CityGML source SRS '{sourceSrs}'. Available SRS values: {availableSrs}. If the file uses a different CRS, set the Spatial Context SRS to match or redraw the context with a supported SRS.",
                        MessageLevel = GH_RuntimeMessageLevel.Error
                    }
                };
            }

            var buildings = new List<Lod2Building>();
            var parsedFileCount = 0;
            var failedFileCount = 0;
            var failedFileNames = new List<string>();
            long totalByteCount = 0;

            stopwatch.Restart();
            foreach (var candidate in candidates)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    using var stream = candidate.OpenRead();
                    var candidateBuildings = Lod2GmlReader.ReadBuildings(stream, candidate.DisplayName, requestBoundingBox, token);
                    buildings.AddRange(candidateBuildings);
                    parsedFileCount++;
                    totalByteCount += candidate.SourceByteLength;
                }
                catch when (!token.IsCancellationRequested)
                {
                    failedFileCount++;
                    if (failedFileNames.Count < 5)
                    {
                        failedFileNames.Add(candidate.DisplayName);
                    }
                }
            }
            timings.ParseAndBuildingFilter = stopwatch.Elapsed;

            if (requestData.LocalSourcePaths is not null && failedFileCount > 0)
                throw new InvalidOperationException($"Failed to parse {failedFileCount} downloaded ATOM CityGML file(s): {string.Join(", ", failedFileNames)}. No partial building result was returned.");

            var layerOrder = candidates
                .Select(candidate => candidate.DisplayName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            stopwatch.Restart();
            var outputData = BuildLod2Output(
                requestData,
                buildings,
                layerOrder,
                sourceSrs,
                token);
            timings.BrepOutput = stopwatch.Elapsed;
            var sourceLabel = BuildLocalSourceLabel(requestData.Source, requestData.SourceKind);
            var statusState = new LocalCityGmlStatusState
            {
                BuildingCount = buildings.Count,
                SourceLabel = sourceLabel,
                SourceSrs = sourceSrs,
                UseAbsoluteCoordinates = requestData.SpatialContext.UseAbsoluteCoordinates,
                RequestBoundingBox = requestBoundingBox,
                ParsedByteCount = totalByteCount,
                SourcePath = requestData.Source,
                SourceKind = requestData.SourceKind,
                ScannedFileCount = scannedFileCount,
                CandidateFileCount = candidates.Count,
                ParsedFileCount = parsedFileCount,
                SkippedByBoundsCount = skippedByBoundsCount,
                FailedFileCount = failedFileCount,
                FailedFileNames = failedFileNames,
                BuildReport = outputData.BuildReport
            };
            GH_RuntimeMessageLevel? messageLevel = buildings.Count == 0
                ? GH_RuntimeMessageLevel.Warning
                : HasLod2BuildWarnings(outputData.BuildReport)
                    ? GH_RuntimeMessageLevel.Remark
                    : null;

            return new LocalCityGmlSolve
            {
                Results = new SolveResults
                {
                    BrepTree = outputData.BrepTree,
                    BuildingCount = buildings.Count,
                    Status = BuildLocalCityGmlStatusMessage(statusState, FormatLocalTimings(timings), requestData.SpatialContext),
                    MessageLevel = messageLevel
                },
                StatusState = statusState,
                ElevationBase = outputData.ElevationBase
            };
        }

        private SolveResults ReuseLocalRepeatEntry(LocalRepeatEntry entry, GH_Structure<GH_Brep> tree, RequestData requestData, string timingsText)
        {
            var status = BuildLocalCityGmlStatusMessage(entry.StatusState, timingsText, requestData.SpatialContext) +
                " Reused the verified repeat result for the unchanged local source and context; the source was not rescanned, reparsed or rebuilt.";
            return new SolveResults
            {
                BrepTree = tree,
                BuildingCount = entry.BuildingCount,
                Status = status,
                MessageLevel = entry.MessageLevel
            };
        }

        private static GH_Structure<GH_Brep> CopyBrepTree(GH_Structure<GH_Brep> source, CancellationToken token)
        {
            var copy = new GH_Structure<GH_Brep>();
            try
            {
                for (var i = 0; i < source.PathCount; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var path = source.Paths[i];
                    copy.EnsurePath(path);
                    foreach (var item in source.Branches[i])
                    {
                        copy.Append(new GH_Brep(item.Value.DuplicateBrep()), path);
                    }
                }

                return copy;
            }
            catch
            {
                // A cancelled or failed copy must not leak the Breps already duplicated.
                DisposeBrepTree(copy);
                throw;
            }
        }

        private static long EstimateBrepMemory(GH_Structure<GH_Brep> tree, CancellationToken token)
        {
            long total = 0;
            foreach (GH_Brep item in tree.AllData(true))
            {
                token.ThrowIfCancellationRequested();
                total += (long)item.Value.MemoryEstimate();
            }

            return total;
        }

        private static void DisposeBrepTree(GH_Structure<GH_Brep> tree)
        {
            foreach (GH_Brep item in tree.AllData(true))
            {
                item.Value.Dispose();
            }
        }

        private string? TryCreateLocalSourceRevision(RequestData requestData, CancellationToken token)
        {
            // The repeat cache is scoped to one normal local file; folders,
            // archives and downloaded file lists never reach this key.
            return Lod2RepeatKeys.CreateRevision(new[] { requestData.Source }, token);
        }

        private SolveResults ComputeSafe(RequestData requestData, CancellationToken cancellationToken)
        {
            try
            {
                return Compute(requestData, cancellationToken);
            }
            catch (Exception ex)
            {
                return new SolveResults
                {
                    Status = ex.Message,
                    MessageLevel = GH_RuntimeMessageLevel.Error
                };
            }
        }

        private SolveResults ComputeLocalCityJsonSource(RequestData requestData, CancellationToken token)
        {
            var sourceFiles = (requestData.LocalSourcePaths ?? new[] { requestData.Source })
                .SelectMany(source => EnumerateLocalCityJsonSourceFiles(source, requestData.SourceKind))
                .Where(file => requestData.LocalSourcePaths is null || IsCityJsonSourceFile(file)).ToList();
            if (sourceFiles.Count == 0)
            {
                return new SolveResults
                {
                    Status = "No CityJSON files were found in the local LoD2 source.",
                    MessageLevel = GH_RuntimeMessageLevel.Warning
                };
            }

            var candidates = new List<(LocalCityGmlSourceFile File, string SourceSrs, CityJsonSourceMetadata Metadata)>();
            var skippedByBoundsCount = 0;
            var failedFileNames = new List<string>();

            foreach (var sourceFile in sourceFiles)
            {
                CityJsonSourceMetadata metadata;
                try
                {
                    using var sourceStream = sourceFile.OpenRead();
                    metadata = CityJsonReader.ReadSourceMetadata(sourceStream, token);
                }
                catch when (requestData.LocalSourcePaths is null && !token.IsCancellationRequested)
                {
                    if (failedFileNames.Count < 5)
                    {
                        failedFileNames.Add(sourceFile.DisplayName);
                    }

                    continue;
                }

                if (requestData.LocalSourcePaths is not null && (string.IsNullOrWhiteSpace(metadata.SrsName) ||
                    !SpatialReferenceTransform.TryTransformXY(metadata.SrsName, requestData.SpatialContext.ResolvedSrs, 0, 0, out _, out _)))
                    throw new InvalidDataException("Downloaded CityJSON has missing or unsupported source CRS metadata.");
                var candidateSrs = ResolveLocalCityGmlSrs(metadata.SrsName, requestData.SpatialContext);

                if (metadata.BoundingBox is not null &&
                    RhinoSpatialContextTools.TryResolveBoundingBoxForSrs(
                        requestData.SpatialContext,
                        candidateSrs,
                        out var contextBoundingBox,
                        out _) &&
                    !RhinoSpatialContextTools.DoBoundingBoxesIntersect(metadata.BoundingBox, contextBoundingBox))
                {
                    skippedByBoundsCount++;
                    continue;
                }

                candidates.Add((sourceFile, candidateSrs, metadata));
            }

            if (candidates.Count == 0)
            {
                return new SolveResults
                {
                    Status = $"No CityJSON building files intersecting the current Spatial Context were found in the LoD2 Source. Scanned {sourceFiles.Count} file(s); skipped {skippedByBoundsCount} outside the Spatial Context using file bounds.",
                    MessageLevel = GH_RuntimeMessageLevel.Warning
                };
            }

            var candidateSrsValues = candidates
                .Select(candidate => candidate.SourceSrs)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (candidateSrsValues.Count > 1)
            {
                return new SolveResults
                {
                    Status = $"The local CityJSON source contains files with multiple source SRS values ({string.Join(", ", candidateSrsValues)}). Split the source into matching CRS groups for now.",
                    MessageLevel = GH_RuntimeMessageLevel.Error
                };
            }

            var sourceSrs = candidateSrsValues[0];
            if (!RhinoSpatialContextTools.TryResolveBoundingBoxForSrs(
                    requestData.SpatialContext,
                    sourceSrs,
                    out var requestBoundingBox,
                    out _))
            {
                var availableSrs = requestData.SpatialContext.BoundingBoxesBySrs.Count == 0
                    ? "none"
                    : string.Join(", ", requestData.SpatialContext.BoundingBoxesBySrs.Keys.OrderBy(key => key));

                return new SolveResults
                {
                    Status = $"The Spatial Context does not include a bounding box for the CityJSON source SRS '{sourceSrs}'. Available SRS values: {availableSrs}.",
                    MessageLevel = GH_RuntimeMessageLevel.Error
                };
            }

            var buildings = new List<Lod2Building>();
            var parsedFileCount = 0;
            long totalByteCount = 0;

            foreach (var candidate in candidates)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    using var cityStream = candidate.File.OpenRead();
                    var displayName = string.IsNullOrWhiteSpace(requestData.LayerName)
                        ? candidate.File.DisplayName
                        : requestData.LayerName;
                    buildings.AddRange(CityJsonReader.ReadBuildings(cityStream, displayName, requestBoundingBox, token));
                    parsedFileCount++;
                    totalByteCount += candidate.File.ByteLength > 0
                        ? candidate.File.ByteLength
                        : 0;
                }
                catch when (requestData.LocalSourcePaths is null && !token.IsCancellationRequested)
                {
                    if (failedFileNames.Count < 5)
                    {
                        failedFileNames.Add(candidate.File.DisplayName);
                    }
                }
            }

            var layerOrder = candidates
                .Select(candidate => string.IsNullOrWhiteSpace(requestData.LayerName) ? candidate.File.DisplayName : requestData.LayerName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var outputData = BuildLod2Output(
                requestData,
                buildings,
                layerOrder,
                sourceSrs,
                token);

            var alignmentNote = requestData.SpatialContext.UseAbsoluteCoordinates
                ? "with absolute elevation."
                : "and aligned them to the shared local terrain/building elevation baseline.";
            var failedNote = failedFileNames.Count == 0
                ? string.Empty
                : $" Example failed file(s): {string.Join(", ", failedFileNames)}.";

            return new SolveResults
            {
                BrepTree = outputData.BrepTree,
                BuildingCount = buildings.Count,
                Status = $"Loaded {buildings.Count} local CityJSON building Brep set(s) from {FormatLocalSourceKind(requestData.SourceKind)} '{BuildLocalSourceLabel(requestData.Source, requestData.SourceKind)}' using source SRS '{sourceSrs}' {alignmentNote} Parsed {outputData.BuildReport.ParsedBuildingCount} building(s), {outputData.BuildReport.ParsedSurfaceCount} source surface(s); created {outputData.BuildReport.OutputBrepCount} Brep object(s) from {outputData.BuildReport.ConstructedSurfaceCount} converted surface(s). Source files: scanned {sourceFiles.Count}, selected {candidates.Count}, parsed {parsedFileCount}, skipped {skippedByBoundsCount} outside the Spatial Context by file bounds, failed {failedFileNames.Count}. Parsed source size: {FormatByteLength(totalByteCount)}. Request bounds {sourceSrs}: {FormatBoundingBox2D(requestBoundingBox)}.{failedNote}" + FormatConversionReport(outputData.BuildReport),
                MessageLevel = buildings.Count == 0
                    ? GH_RuntimeMessageLevel.Warning
                    : HasLod2BuildWarnings(outputData.BuildReport) || failedFileNames.Count > 0
                        ? GH_RuntimeMessageLevel.Remark
                        : null
            };
        }

        private static Lod2OutputData BuildLod2Output(
            RequestData requestData,
            IReadOnlyList<Lod2Building> buildings,
            IReadOnlyList<string> layerOrder,
            string sourceSrs,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var placementPoint = new Point3d(
                requestData.SpatialContext.PlacementOrigin.X,
                requestData.SpatialContext.PlacementOrigin.Y,
                0.0);
            var elevationBase = requestData.SpatialContext.UseAbsoluteCoordinates
                ? 0.0
                : SpatialElevationBaselineCache.ResolveOrStore(
                    requestData.SpatialContext,
                    RhinoSpatialLod2OutputBuilder.CalculateElevationBase(buildings));
            var brepTree = RhinoSpatialLod2OutputBuilder.BuildBrepTree(
                buildings,
                layerOrder,
                sourceSrs,
                requestData.SpatialContext.ResolvedSrs,
                placementPoint,
                requestData.SpatialContext.UseAbsoluteCoordinates,
                elevationBase,
                out var buildReport,
                token);

            return new Lod2OutputData
            {
                BrepTree = brepTree,
                BuildReport = buildReport,
                ElevationBase = elevationBase
            };
        }

        private static bool HasLod2BuildWarnings(RhinoSpatialLod2OutputBuilder.BuildReport buildReport)
        {
            return buildReport.UnresolvedReferences > 0 ||
                   buildReport.OpenParts > 0 ||
                   buildReport.FailedSurfaceBrepCount > 0 ||
                   buildReport.MalformedLoopSurfaceCount > 0 ||
                   buildReport.RepairedBoundaryCount > 0 ||
                   buildReport.BuildingsWithoutOutputCount > 0;
        }

        private static string FormatConversionReport(RhinoSpatialLod2OutputBuilder.BuildReport buildReport)
        {
            var diagnosticNote = string.Empty;
            if (buildReport.UnresolvedReferences > 0)
            {
                diagnosticNote += $" Could not resolve {buildReport.UnresolvedReferences} CityGML surface reference(s). Check for missing or duplicate polygon IDs.";
            }

            var skippedSurfaceCount = buildReport.MalformedLoopSurfaceCount +
                                      buildReport.DuplicateSurfaceCount +
                                      buildReport.FailedSurfaceBrepCount;
            if (buildReport.BuildingsWithoutOutputCount > 0)
            {
                diagnosticNote += $" {buildReport.BuildingsWithoutOutputCount} returned building(s) produced no usable Breps.";
                if (buildReport.BuildingsWithoutOutputIds.Count > 0)
                {
                    diagnosticNote += $" Example no-output building id(s): {string.Join(", ", buildReport.BuildingsWithoutOutputIds)}.";
                }
            }

            if (skippedSurfaceCount > 0)
            {
                diagnosticNote +=
                    $" Skipped {skippedSurfaceCount} surface(s): {buildReport.MalformedLoopSurfaceCount} malformed loop(s), " +
                    $"{buildReport.DuplicateSurfaceCount} duplicate(s), {buildReport.FailedSurfaceBrepCount} conversion failure(s).";
            }

            if (buildReport.FailedFaceExamples.Count > 0)
                diagnosticNote += $" Failed faces: {string.Join(", ", buildReport.FailedFaceExamples)}.";
            if (buildReport.RepairedBoundaryCount > 0)
            {
                diagnosticNote += $" Repaired {buildReport.RepairedBoundaryCount} boundary ring(s) that immediately retraced the same segment; no corners were moved or added.";
                if (buildReport.RepairedBoundaryExamples.Count > 0)
                    diagnosticNote += $" Repaired examples: {string.Join(", ", buildReport.RepairedBoundaryExamples)}.";
            }
            if (buildReport.JoinsWithMovedVertices > 0)
                diagnosticNote += $" Kept separate faces for {buildReport.JoinsWithMovedVertices} part(s) because joining would move or merge source vertices.";
            if (buildReport.ClosedParts + buildReport.OpenParts > 0)
                diagnosticNote += $" Source solids converted to closed polysurfaces: {buildReport.ClosedParts}. Unjoined parts: {buildReport.OpenParts}.";
            if (buildReport.OpenExamples.Count > 0)
                diagnosticNote += $" Unjoined examples: {string.Join(", ", buildReport.OpenExamples)}.";

            return diagnosticNote;
        }

        private static string BuildStatusSuffix(string statusNote)
        {
            return string.IsNullOrWhiteSpace(statusNote)
                ? string.Empty
                : $" {statusNote}";
        }

        private static string BuildStatusMessage(
            int buildingCount,
            string layerName,
            string requestSrs,
            bool useAbsoluteCoordinates,
            SpatialContext2D spatialContext,
            BoundingBox2D requestBoundingBox,
            BoundingBox2D? queryBoundingBox,
            double requestBufferMeters,
            int returnedBuildingCount,
            int responseLengthBytes,
            string responseStatusNote,
            RhinoSpatialLod2OutputBuilder.BuildReport buildReport)
        {
            if (buildingCount == 0)
            {
                var noDataStatus = returnedBuildingCount > 0
                    ? $"The buffered LoD2 WFS request returned {returnedBuildingCount} building(s), but none intersected the current Spatial Context."
                    : "No LoD2 buildings were returned inside the current Spatial Context.";
                if (queryBoundingBox is not null)
                {
                    noDataStatus += $" WFS query used a {FormatNumber(requestBufferMeters)} m buffer: {FormatBoundingBox2D(queryBoundingBox)}.";
                }

                return string.IsNullOrWhiteSpace(responseStatusNote)
                    ? noDataStatus
                    : $"{noDataStatus} {responseStatusNote}";
            }

            var alignmentNote = useAbsoluteCoordinates
                ? "with absolute elevation."
                : "and aligned them to the shared local terrain/building elevation baseline.";
            var diagnosticNote =
                $" Parsed {buildReport.ParsedBuildingCount} building(s), {buildReport.ParsedSurfaceCount} source surface(s); " +
                $"created {buildReport.OutputBrepCount} Brep object(s) from {buildReport.ConstructedSurfaceCount} converted surface(s).";
            if (returnedBuildingCount != buildReport.ParsedBuildingCount)
            {
                diagnosticNote += $" WFS returned {returnedBuildingCount} building(s); kept {buildReport.ParsedBuildingCount} intersecting the Spatial Context.";
            }

            if (queryBoundingBox is not null)
            {
                diagnosticNote += $" WFS query used a {FormatNumber(requestBufferMeters)} m buffer: {FormatBoundingBox2D(queryBoundingBox)}.";
            }

            diagnosticNote += $" Response size: {FormatByteLength(responseLengthBytes)}.";
            diagnosticNote += $" Request bounds {requestSrs}: {FormatBoundingBox2D(requestBoundingBox)}.";
            diagnosticNote += $" Context local XY bounds: {FormatLocalContextBounds(spatialContext)}.";
            diagnosticNote += buildReport.TransformedSurfaceBounds.HasValue
                ? $" Returned LoD2 local bounds: {FormatBoundingBox(buildReport.TransformedSurfaceBounds.Value)}."
                : " Returned LoD2 local bounds: none.";
            diagnosticNote += buildReport.OutputBrepBounds.HasValue
                ? $" Output Brep bounds: {FormatBoundingBox(buildReport.OutputBrepBounds.Value)}."
                : " Output Brep bounds: none.";

            diagnosticNote += FormatConversionReport(buildReport);
            return $"Loaded {buildingCount} LoD2 building Brep set(s) from layer '{layerName}' using request SRS '{requestSrs}' {alignmentNote}{diagnosticNote}{BuildStatusSuffix(responseStatusNote)}";
        }

        private static string BuildLocalCityGmlStatusMessage(
            LocalCityGmlStatusState state,
            string timingsText,
            SpatialContext2D spatialContext)
        {
            if (state.BuildingCount == 0)
            {
                var emptyStatus = $"No usable building parts were found within the selected bounds in '{state.SourceSrs}' ({FormatBoundingBox2D(state.RequestBoundingBox)}).";
                return $"{emptyStatus} Scanned {state.ScannedFileCount} file(s), selected {state.CandidateFileCount}, parsed {state.ParsedFileCount}, skipped {state.SkippedByBoundsCount} outside the Spatial Context by file bounds, failed {state.FailedFileCount}. Timings: {timingsText}.";
            }

            var alignmentNote = state.UseAbsoluteCoordinates
                ? "with absolute elevation."
                : "and aligned them to the shared local terrain/building elevation baseline.";
            var diagnosticNote =
                $" Parsed {state.BuildReport.ParsedBuildingCount} building(s), {state.BuildReport.ParsedSurfaceCount} source surface(s); " +
                $"created {state.BuildReport.OutputBrepCount} Brep object(s) from {state.BuildReport.ConstructedSurfaceCount} converted surface(s).";
            diagnosticNote += $" Source files: scanned {state.ScannedFileCount}, selected {state.CandidateFileCount}, parsed {state.ParsedFileCount}, skipped {state.SkippedByBoundsCount} outside the Spatial Context by file bounds, failed {state.FailedFileCount}.";
            diagnosticNote += " Selected parts can extend beyond the study boundary.";
            diagnosticNote += $" Timings: {timingsText}.";
            diagnosticNote += $" Parsed source size: {FormatByteLength(state.ParsedByteCount)}.";
            diagnosticNote += $" Source bounds {state.SourceSrs}: {FormatBoundingBox2D(state.RequestBoundingBox)}.";
            diagnosticNote += $" Context local XY bounds: {FormatLocalContextBounds(spatialContext)}.";
            diagnosticNote += state.BuildReport.TransformedSurfaceBounds.HasValue
                ? $" Returned CityGML local bounds: {FormatBoundingBox(state.BuildReport.TransformedSurfaceBounds.Value)}."
                : " Returned CityGML local bounds: none.";
            diagnosticNote += state.BuildReport.OutputBrepBounds.HasValue
                ? $" Output Brep bounds: {FormatBoundingBox(state.BuildReport.OutputBrepBounds.Value)}."
                : " Output Brep bounds: none.";

            if (state.FailedFileNames.Count > 0)
            {
                diagnosticNote += $" Example failed file(s): {string.Join(", ", state.FailedFileNames)}.";
            }

            diagnosticNote += FormatConversionReport(state.BuildReport);
            return $"Loaded {state.BuildingCount} local CityGML building Brep set(s) from {FormatLocalSourceKind(state.SourceKind)} '{BuildLocalSourceLabel(state.SourcePath, state.SourceKind)}' as '{state.SourceLabel}' using source SRS '{state.SourceSrs}' {alignmentNote}{diagnosticNote}";
        }

        private static string ResolveLocalCityGmlSrs(string fileSrs, SpatialContext2D spatialContext)
        {
            var normalizedFileSrs = RhinoSpatialContextTools.NormalizeSrsKey(SpatialReferenceTransform.NormalizeSrs(fileSrs));

            return string.IsNullOrWhiteSpace(normalizedFileSrs)
                ? RhinoSpatialContextTools.NormalizeSrsKey(spatialContext.ResolvedSrs)
                : normalizedFileSrs;
        }

        private static List<LocalCityGmlCandidate> LoadLocalCityGmlCandidates(
            RequestData requestData,
            Lod2SourceKind sourceKind,
            CancellationToken token,
            out int scannedFileCount,
            out int skippedByBoundsCount)
        {
            scannedFileCount = 0;
            skippedByBoundsCount = 0;
            var candidates = new List<LocalCityGmlCandidate>();

            foreach (var sourceFile in (requestData.LocalSourcePaths ?? new[] { requestData.Source })
                         .SelectMany(source => EnumerateLocalSourceFiles(source, sourceKind)))
            {
                scannedFileCount++;

                if (requestData.LocalSourcePaths is not null)
                {
                    using var documentStream = sourceFile.OpenRead();
                    if (!Lod2GmlReader.IsCityGmlDocument(documentStream)) continue;
                }

                CityGmlSourceMetadata sourceMetadata;
                using (var sourceStream = sourceFile.OpenRead())
                {
                    sourceMetadata = Lod2GmlReader.ReadSourceMetadata(sourceStream, token);
                }

                var sourceSrs = ResolveLocalCityGmlSrs(sourceMetadata.SrsName, requestData.SpatialContext);
                if (requestData.LocalSourcePaths is not null &&
                    (string.IsNullOrWhiteSpace(sourceMetadata.SrsName) ||
                     !SpatialReferenceTransform.TryTransformXY(sourceSrs, requestData.SpatialContext.ResolvedSrs, 0, 0, out _, out _)))
                    throw new InvalidOperationException($"Downloaded ATOM file '{sourceFile.DisplayName}' has missing or unsupported source CRS metadata. No approximate placement was used.");
                var sourceBoundingBox = sourceMetadata.BoundingBox;

                if (sourceBoundingBox is not null &&
                    RhinoSpatialContextTools.TryResolveBoundingBoxForSrs(
                        requestData.SpatialContext,
                        sourceSrs,
                        out var contextBoundingBox,
                        out _) &&
                    !RhinoSpatialContextTools.DoBoundingBoxesIntersect(sourceBoundingBox, contextBoundingBox))
                {
                    skippedByBoundsCount++;
                    continue;
                }

                var displayName = string.IsNullOrWhiteSpace(requestData.LayerName)
                    ? sourceFile.DisplayName
                    : requestData.LayerName;
                candidates.Add(new LocalCityGmlCandidate(
                    displayName,
                    sourceFile.SourcePath,
                    sourceFile.OpenRead,
                    sourceSrs,
                    sourceBoundingBox,
                    sourceFile.ByteLength));
            }

            return candidates;
        }

        private static IEnumerable<LocalCityGmlSourceFile> EnumerateLocalSourceFiles(string source, Lod2SourceKind sourceKind)
        {
            if (sourceKind == Lod2SourceKind.File)
            {
                if (IsCityGmlFileName(source))
                {
                    yield return new LocalCityGmlSourceFile(
                        Path.GetFileNameWithoutExtension(source),
                        source,
                        () => File.OpenRead(source),
                        new FileInfo(source).Length);
                }

                yield break;
            }

            if (sourceKind == Lod2SourceKind.Directory)
            {
                foreach (var filePath in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories)
                             .Where(IsCityGmlFileName)
                             .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
                {
                    yield return new LocalCityGmlSourceFile(
                        Path.GetFileNameWithoutExtension(filePath),
                        filePath,
                        () => File.OpenRead(filePath),
                        new FileInfo(filePath).Length);
                }

                yield break;
            }

            if (sourceKind == Lod2SourceKind.Zip)
            {
                using var archive = ZipFile.OpenRead(source);
                foreach (var entry in archive.Entries
                             .Where(entry => IsCityGmlFileName(entry.FullName))
                             .OrderBy(entry => entry.FullName, StringComparer.OrdinalIgnoreCase))
                {
                    var entryName = entry.FullName;
                    yield return new LocalCityGmlSourceFile(
                        Path.GetFileNameWithoutExtension(entry.FullName),
                        $"{source}!{entry.FullName}",
                        () => OpenZipEntryReadStream(source, entryName),
                        entry.Length);
                }
            }
        }

        private static Stream OpenZipEntryReadStream(string zipPath, string entryName)
        {
            var archive = ZipFile.OpenRead(zipPath);
            var entry = archive.GetEntry(entryName);
            if (entry is null)
            {
                archive.Dispose();
                throw new FileNotFoundException($"ZIP entry was not found: {entryName}", entryName);
            }

            return new ZipEntryReadStream(archive, entry.Open());
        }

        private sealed class ZipEntryReadStream : Stream
        {
            private readonly ZipArchive _archive;
            private readonly Stream _innerStream;

            public ZipEntryReadStream(ZipArchive archive, Stream innerStream)
            {
                _archive = archive;
                _innerStream = innerStream;
            }

            public override bool CanRead => _innerStream.CanRead;

            public override bool CanSeek => _innerStream.CanSeek;

            public override bool CanWrite => false;

            public override long Length => _innerStream.Length;

            public override long Position
            {
                get => _innerStream.Position;
                set => _innerStream.Position = value;
            }

            public override void Flush()
            {
                _innerStream.Flush();
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                return _innerStream.Read(buffer, offset, count);
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                return _innerStream.Seek(offset, origin);
            }

            public override void SetLength(long value)
            {
                _innerStream.SetLength(value);
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                throw new NotSupportedException();
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    _innerStream.Dispose();
                    _archive.Dispose();
                }

                base.Dispose(disposing);
            }
        }

        private static bool IsCityGmlFileName(string fileName)
        {
            var extension = Path.GetExtension(fileName);
            return extension.Equals(".gml", StringComparison.OrdinalIgnoreCase) ||
                   extension.Equals(".xml", StringComparison.OrdinalIgnoreCase) ||
                   extension.Equals(".citygml", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsCityJsonFileName(string fileName)
        {
            var extension = Path.GetExtension(fileName);
            return extension.Equals(".json", StringComparison.OrdinalIgnoreCase) ||
                   extension.Equals(".cityjson", StringComparison.OrdinalIgnoreCase) ||
                   extension.Equals(".jsonl", StringComparison.OrdinalIgnoreCase);
        }

        private static bool LocalSourceContainsCityJson(string source, Lod2SourceKind sourceKind)
        {
            return EnumerateLocalCityJsonSourceFiles(source, sourceKind).Any();
        }

        private static IEnumerable<LocalCityGmlSourceFile> EnumerateLocalCityJsonSourceFiles(string source, Lod2SourceKind sourceKind)
        {
            if (sourceKind == Lod2SourceKind.File)
            {
                if (IsCityJsonFileName(source))
                {
                    yield return new LocalCityGmlSourceFile(
                        Path.GetFileNameWithoutExtension(source),
                        source,
                        () => File.OpenRead(source),
                        new FileInfo(source).Length);
                }

                yield break;
            }

            if (sourceKind == Lod2SourceKind.Directory)
            {
                foreach (var filePath in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories)
                             .Where(IsCityJsonFileName)
                             .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
                {
                    yield return new LocalCityGmlSourceFile(
                        Path.GetFileNameWithoutExtension(filePath),
                        filePath,
                        () => File.OpenRead(filePath),
                        new FileInfo(filePath).Length);
                }

                yield break;
            }

            if (sourceKind == Lod2SourceKind.Zip)
            {
                using var archive = ZipFile.OpenRead(source);
                foreach (var entry in archive.Entries
                             .Where(entry => IsCityJsonFileName(entry.FullName))
                             .OrderBy(entry => entry.FullName, StringComparer.OrdinalIgnoreCase))
                {
                    var entryName = entry.FullName;
                    yield return new LocalCityGmlSourceFile(
                        Path.GetFileNameWithoutExtension(entry.FullName),
                        $"{source}!{entry.FullName}",
                        () => OpenZipEntryReadStream(source, entryName),
                        entry.Length);
                }
            }
        }

        private static Lod2SourceKind ResolveSourceKind(string source)
        {
            if (IsUrlSource(source))
            {
                return Lod2SourceKind.Url;
            }

            if (Directory.Exists(source))
            {
                return Lod2SourceKind.Directory;
            }

            if (Path.GetExtension(source).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            {
                return Lod2SourceKind.Zip;
            }

            return Lod2SourceKind.File;
        }

        private static bool IsUrlSource(string source)
        {
            return Uri.TryCreate(source, UriKind.Absolute, out var uri) &&
                   (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                    uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));
        }

        private static string BuildLocalSourceLabel(string source, Lod2SourceKind sourceKind)
        {
            return sourceKind == Lod2SourceKind.Directory
                ? new DirectoryInfo(source).Name
                : Path.GetFileName(source);
        }

        private static string FormatLocalSourceKind(Lod2SourceKind sourceKind)
        {
            return sourceKind switch
            {
                Lod2SourceKind.Directory => "folder",
                Lod2SourceKind.Zip => "ZIP",
                _ => "file"
            };
        }

        private static BoundingBox2D CreateBufferedBoundingBox(BoundingBox2D boundingBox, string srsName, double bufferMeters)
        {
            if (bufferMeters <= 0.0)
            {
                return boundingBox;
            }

            var normalizedSrs = RhinoSpatialContextTools.NormalizeSrsKey(srsName);
            if (normalizedSrs == "EPSG:4326" || normalizedSrs == "EPSG:4258" || normalizedSrs == "EPSG:7423" || normalizedSrs == "EPSG:4283" || normalizedSrs == "EPSG:7844")
            {
                var centerLatitude = (boundingBox.MinY + boundingBox.MaxY) * 0.5;
                var latitudeBuffer = bufferMeters / 111_320.0;
                var longitudeMeters = Math.Max(1_000.0, 111_320.0 * Math.Cos(centerLatitude * Math.PI / 180.0));
                var longitudeBuffer = bufferMeters / longitudeMeters;

                return new BoundingBox2D(
                    boundingBox.MinX - longitudeBuffer,
                    boundingBox.MinY - latitudeBuffer,
                    boundingBox.MaxX + longitudeBuffer,
                    boundingBox.MaxY + latitudeBuffer);
            }

            return new BoundingBox2D(
                boundingBox.MinX - bufferMeters,
                boundingBox.MinY - bufferMeters,
                boundingBox.MaxX + bufferMeters,
                boundingBox.MaxY + bufferMeters);
        }

        private static string FormatBoundingBox2D(BoundingBox2D bounds)
        {
            return $"X {FormatNumber(bounds.MinX)}..{FormatNumber(bounds.MaxX)}, Y {FormatNumber(bounds.MinY)}..{FormatNumber(bounds.MaxY)}";
        }

        private static string FormatLocalContextBounds(SpatialContext2D spatialContext)
        {
            if (spatialContext.UseAbsoluteCoordinates)
            {
                return FormatBoundingBox2D(spatialContext.PlacementBoundingBox);
            }

            var origin = spatialContext.PlacementOrigin;
            return $"X {FormatNumber(spatialContext.PlacementBoundingBox.MinX - origin.X)}..{FormatNumber(spatialContext.PlacementBoundingBox.MaxX - origin.X)}, " +
                   $"Y {FormatNumber(spatialContext.PlacementBoundingBox.MinY - origin.Y)}..{FormatNumber(spatialContext.PlacementBoundingBox.MaxY - origin.Y)}";
        }

        private static string FormatBoundingBox(BoundingBox bounds)
        {
            return $"X {FormatNumber(bounds.Min.X)}..{FormatNumber(bounds.Max.X)}, " +
                   $"Y {FormatNumber(bounds.Min.Y)}..{FormatNumber(bounds.Max.Y)}, " +
                   $"Z {FormatNumber(bounds.Min.Z)}..{FormatNumber(bounds.Max.Z)}";
        }

        private static string FormatNumber(double value)
        {
            return value.ToString("0.###", CultureInfo.InvariantCulture);
        }

        private static string FormatByteLength(long byteLength)
        {
            return byteLength >= 1024 * 1024
                ? $"{(byteLength / 1024.0 / 1024.0).ToString("0.##", CultureInfo.InvariantCulture)} MB"
                : $"{(byteLength / 1024.0).ToString("0.#", CultureInfo.InvariantCulture)} KB";
        }

        private static string FormatLocalTimings(LocalCityGmlTimings timings)
        {
            return $"source scan {FormatDuration(timings.CandidateScan)}, " +
                   $"parse/building filter {FormatDuration(timings.ParseAndBuildingFilter)}, " +
                   $"Brep output {FormatDuration(timings.BrepOutput)}";
        }

        private static string FormatDuration(TimeSpan duration)
        {
            if (duration.TotalMinutes >= 1.0)
            {
                return $"{duration.TotalMinutes.ToString("0.##", CultureInfo.InvariantCulture)} min";
            }

            if (duration.TotalSeconds >= 1.0)
            {
                return $"{duration.TotalSeconds.ToString("0.##", CultureInfo.InvariantCulture)} s";
            }

            return $"{duration.TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture)} ms";
        }

        private void NormalizeComponentLayout()
        {
            var changed = false;

            if (Params.Input.Count > 0)
            {
                changed |= SetParameterMetadata(
                    Params.Input[0],
                    "LoD2 Source",
                    "LoD2 Source",
                    "LoD2 WFS, building OGC API, STAC collection or ATOM service URL, local CityGML/GML/XML/CityJSON file, folder, or ZIP archive. If left empty, RhinoSpatial will try to inherit a WFS URL from the connected Layer input.");
                Params.Input[0].Optional = true;
            }

            if (Params.Input.Count > 1)
            {
                changed |= SetParameterMetadata(
                    Params.Input[1],
                    "Layer",
                    "Layer",
                    "Optional WFS layer name, building API/STAC collection ID, or output label for ATOM/local sources.");
                Params.Input[1].Optional = true;
            }

            if (Params.Input.Count > 2)
            {
                changed |= SetParameterMetadata(
                    Params.Input[2],
                    "Spatial Context",
                    "Spatial Context",
                    "Shared RhinoSpatial study area used to select, filter and align LoD2 buildings.");
            }

            while (Params.Input.Count > 3)
            {
                Params.UnregisterInputParameter(Params.Input[3], true);
                changed = true;
            }

            if (Params.Output.Count > 0)
            {
                changed |= SetParameterMetadata(
                    Params.Output[0],
                    "Buildings",
                    "Buildings",
                    "LoD2 building Breps grouped by layer and building.");
            }

            if (Params.Output.Count < 2)
            {
                Params.RegisterOutputParam(new Grasshopper.Kernel.Parameters.Param_String
                {
                    Name = "Status",
                    NickName = "Status",
                    Description = "Status and diagnostic information from the LoD2 loader.",
                    Access = GH_ParamAccess.item
                });
                changed = true;
            }
            else
            {
                changed |= SetParameterMetadata(
                    Params.Output[1],
                    "Status",
                    "Status",
                    "Status and diagnostic information from the LoD2 loader.");
            }

            if (changed)
            {
                Params.OnParametersChanged();
            }
        }

        private static bool SetParameterMetadata(IGH_Param parameter, string name, string nickName, string description)
        {
            var changed = false;
            if (!string.Equals(parameter.Name, name, StringComparison.Ordinal))
            {
                parameter.Name = name;
                changed = true;
            }

            if (!string.Equals(parameter.NickName, nickName, StringComparison.Ordinal))
            {
                parameter.NickName = nickName;
                changed = true;
            }

            if (!string.Equals(parameter.Description, description, StringComparison.Ordinal))
            {
                parameter.Description = description;
                changed = true;
            }

            return changed;
        }

        private static ResolvedLayer ResolveLayer(WfsCapabilitiesInfo capabilities, string? requestedLayerName)
        {
            if (!string.IsNullOrWhiteSpace(requestedLayerName))
            {
                var explicitLayer = capabilities.Layers.FirstOrDefault(layer =>
                    string.Equals(layer.Name, requestedLayerName, StringComparison.OrdinalIgnoreCase));

                if (explicitLayer is null)
                {
                    throw new InvalidOperationException($"The LoD2 layer '{requestedLayerName}' was not found in the WFS service.");
                }

                return new ResolvedLayer
                {
                    LayerName = explicitLayer.Name,
                    LayerInfo = explicitLayer
                };
            }

            if (capabilities.Layers.Count == 1)
            {
                return new ResolvedLayer
                {
                    LayerName = capabilities.Layers[0].Name,
                    LayerInfo = capabilities.Layers[0]
                };
            }

            var preferredLayer = capabilities.Layers
                .OrderByDescending(layer => ScoreLayer(layer))
                .ThenBy(layer => layer.Name, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();

            if (preferredLayer is null)
            {
                throw new InvalidOperationException("No usable LoD2 layer could be resolved from the WFS service.");
            }

            return new ResolvedLayer
            {
                LayerName = preferredLayer.Name,
                LayerInfo = preferredLayer
            };
        }

        private static int ScoreLayer(WfsLayerInfo layer)
        {
            var text = $"{layer.Name} {layer.Title}";
            var score = 0;

            if (text.Contains("building", StringComparison.OrdinalIgnoreCase))
            {
                score += 100;
            }

            if (text.Contains("lod2", StringComparison.OrdinalIgnoreCase))
            {
                score += 80;
            }

            if (text.Contains("bu-core3d", StringComparison.OrdinalIgnoreCase))
            {
                score += 50;
            }

            return score;
        }

        private static string ResolveRequestSrs(WfsLayerInfo layerInfo, SpatialContext2D spatialContext)
        {
            var candidates = new List<string>();

            if (!string.IsNullOrWhiteSpace(layerInfo.DefaultSrs))
            {
                candidates.Add(layerInfo.DefaultSrs);
            }

            candidates.AddRange(layerInfo.OtherSrs);

            foreach (var candidate in candidates)
            {
                var normalized = RhinoSpatialContextTools.NormalizeSrsKey(candidate);

                if (normalized == "EPSG:7423")
                {
                    return normalized;
                }
            }

            foreach (var candidate in candidates)
            {
                var normalized = RhinoSpatialContextTools.NormalizeSrsKey(candidate);
                if (spatialContext.BoundingBoxesBySrs.ContainsKey(normalized) &&
                    normalized != "EPSG:4326")
                {
                    return normalized;
                }
            }

            foreach (var candidate in candidates)
            {
                var normalized = RhinoSpatialContextTools.NormalizeSrsKey(candidate);

                if (normalized == "EPSG:4326")
                {
                    return normalized;
                }
            }

            return RhinoSpatialContextTools.NormalizeSrsKey(layerInfo.DefaultSrs);
        }

    }
}
