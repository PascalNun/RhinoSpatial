using System.Threading;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using GH_IO.Serialization;
using Grasshopper.Kernel;
using RhinoSpatial.Core;

namespace RhinoSpatial
{
    public class SpatialContextComponent : GH_TaskCapableComponent<SpatialContextComponent.SolveResults>
    {
        private const string PersistedSelectionChunk = "PersistedSelection";
        private const string BoundingBox4326Key = "BoundingBox4326";
        private const string BoundingBox25832Key = "BoundingBox25832";
        private const string BoundingBox25833Key = "BoundingBox25833";
        private const string BoundingBox27700Key = "BoundingBox27700";
        private const string BoundingBox3857Key = "BoundingBox3857";
        private const string BoundingBox4283Key = "BoundingBox4283";
        private const string BoundingBox7844Key = "BoundingBox7844";

        private readonly WfsClient _wfsClient = new();
        private readonly RemoteReferenceMetadataReader _remoteReference = new();
        private readonly WmsClient _wmsClient = new();
        private readonly WcsClient _wcsClient = new();
        private bool _lastOpenMapRequest;
        private Guid _mapSession;
        private string? _studyId;
        private CancellationTokenSource? _mapLoadCancellation;
        private string _mapReferenceIdentity = string.Empty;
        private SpatialContextHelperHost.SpatialContextSelection _persistedSelection = new(
            string.Empty,
            string.Empty,
            string.Empty,
            string.Empty,
            string.Empty,
            string.Empty,
            string.Empty);

        public class SolveResults
        {
            public string SpatialContextText { get; init; } = string.Empty;

            public string Status { get; init; } = string.Empty;

            public GH_RuntimeMessageLevel? MessageLevel { get; init; }
        }

        private class RequestData
        {
            public string BaseUrl { get; init; } = string.Empty;

            public string LayerSelection { get; init; } = string.Empty;

            public string RequestedSrs { get; init; } = string.Empty;

            public bool UseAbsoluteCoordinates { get; init; }
        }

        public SpatialContextComponent()
            : base("Spatial Context", "Spatial Context",
                "Open the map helper and output a shared spatial context for RhinoSpatial sources.",
                "RhinoSpatial", "Context")
        {
        }

        public override GH_Exposure Exposure => GH_Exposure.secondary;

        public override void AddedToDocument(GH_Document document)
        {
            base.AddedToDocument(document);
            _studyId = SpatialStudyIdentity.ForDocument(document);
            SpatialContextHelperHost.RemoveSession(_mapSession);
            SpatialContextHelperHost.SelectionChanged -= HandleSelectionChanged;
            _mapSession = Guid.NewGuid();
            SpatialContextHelperHost.RegisterSession(_mapSession);
            SpatialContextHelperHost.SelectionChanged += HandleSelectionChanged;
        }

        public override void RemovedFromDocument(GH_Document document)
        {
            SpatialContextHelperHost.RemoveSession(_mapSession);
            _mapSession = Guid.Empty;
            _lastOpenMapRequest = false;
            _mapLoadCancellation?.Cancel();
            _mapLoadCancellation?.Dispose();
            _mapLoadCancellation = null;
            SpatialContextHelperHost.SelectionChanged -= HandleSelectionChanged;
            base.RemovedFromDocument(document);
        }

        public override bool Write(GH_IWriter writer)
        {
            var result = base.Write(writer);

            if (!_persistedSelection.HasSelection)
            {
                return result;
            }

            var chunk = writer.CreateChunk(PersistedSelectionChunk);
            chunk.SetString(BoundingBox4326Key, _persistedSelection.BoundingBox4326);
            chunk.SetString(BoundingBox25832Key, _persistedSelection.BoundingBox25832);
            chunk.SetString(BoundingBox25833Key, _persistedSelection.BoundingBox25833);
            chunk.SetString(BoundingBox27700Key, _persistedSelection.BoundingBox27700);
            chunk.SetString(BoundingBox3857Key, _persistedSelection.BoundingBox3857);
            chunk.SetString(BoundingBox4283Key, _persistedSelection.BoundingBox4283);
            chunk.SetString(BoundingBox7844Key, _persistedSelection.BoundingBox7844);
            return result;
        }

        public override bool Read(GH_IReader reader)
        {
            var result = base.Read(reader);
            _persistedSelection = ReadPersistedSelection(reader);
            return result;
        }

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
            pManager.AddTextParameter("SRS", "SRS", "Optional manual SRS override. If you already know the projection, enter it here and Spatial Context can work without any reference inputs.", GH_ParamAccess.item, string.Empty);
            pManager.AddTextParameter("Reference Source", "Reference", "Optional WFS, WMS, or WCS service URL, local geospatial file, folder, or supported ZIP used only to detect an initial extent and SRS for the map helper.", GH_ParamAccess.item);
            pManager.AddTextParameter("Reference Layer Name", "Reference Layer", "Optional single service layer or coverage name. Local reference files do not need this input. If multiple entries are connected, RhinoSpatial ignores them and uses the source-wide extent instead.", GH_ParamAccess.item);
            pManager.AddBooleanParameter("Open Map", "Open Map", "Open the integrated map helper in your browser. Connect a Button to trigger it.", GH_ParamAccess.item, false);
            pManager.AddBooleanParameter("Use Absolute Coordinates", "Use Absolute Coordinates", "If true, sources using this Spatial Context keep source coordinates. If false, RhinoSpatial localizes geometry and imagery near the Rhino origin.", GH_ParamAccess.item, false);

            pManager[1].Optional = true;
            pManager[2].Optional = true;
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddTextParameter("Spatial Context", "Spatial Context", "Shared spatial selection and placement context for RhinoSpatial sources.", GH_ParamAccess.item);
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
                    var token = CancelToken;
                    Task<SolveResults> task = Task.Run(() => ComputeSafe(requestData, token), token);
                    TaskList.Add(task);
                    return;
                }

                if (CancelToken.IsCancellationRequested) return;
                if (!GetSolveResults(dataAccess, out SolveResults result))
                {
                    result = ComputeSafe(requestData, CancelToken);
                }

                if (CancelToken.IsCancellationRequested) return;
                if (!string.IsNullOrWhiteSpace(result.Status) && result.MessageLevel.HasValue)
                {
                    AddRuntimeMessage(result.MessageLevel.Value, result.Status);
                }

                if (!string.IsNullOrWhiteSpace(result.SpatialContextText))
                {
                    dataAccess.SetData(0, result.SpatialContextText);
                }
            }
            catch (Exception ex)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, ex.Message);
            }
        }

        protected override System.Drawing.Bitmap? Icon => IconLoader.Load("RhinoSpatial.Resources.SpatialContext.png");

        public override Guid ComponentGuid => new Guid("2096d34f-eb85-4b18-8c9d-6b292b2f6e5e");

        private bool TryGetRequestData(IGH_DataAccess dataAccess, out RequestData requestData)
        {
            requestData = new RequestData();

            string? requestedSrs = null;
            var openMap = false;
            var useAbsoluteCoordinates = false;
            string? baseUrl = null;
            string? layerSelection = null;

            dataAccess.GetData(0, ref requestedSrs);
            dataAccess.GetData(1, ref baseUrl);
            dataAccess.GetData(2, ref layerSelection);
            dataAccess.GetData(3, ref openMap);
            dataAccess.GetData(4, ref useAbsoluteCoordinates);

            if (Params.Input.Count > 2 && Params.Input[2].VolatileDataCount > 1)
            {
                layerSelection = null;
            }

            HandleOpenMap(openMap, baseUrl, layerSelection, requestedSrs);

            requestData = new RequestData
            {
                BaseUrl = string.IsNullOrWhiteSpace(baseUrl) ? string.Empty : baseUrl.Trim(),
                LayerSelection = string.IsNullOrWhiteSpace(layerSelection) ? string.Empty : layerSelection.Trim(),
                RequestedSrs = string.IsNullOrWhiteSpace(requestedSrs) ? string.Empty : requestedSrs.Trim(),
                UseAbsoluteCoordinates = useAbsoluteCoordinates
            };

            return true;
        }

        private SolveResults Compute(RequestData requestData, CancellationToken token)
        {
            var selection = GetActiveSelection();

            if (!selection.HasSelection)
            {
                return new SolveResults
                {
                    Status = "Open the map, draw a rectangle, then this component will output the current spatial context.",
                    MessageLevel = GH_RuntimeMessageLevel.Warning
                };
            }

            var srsResolution = ResolveSrsName(requestData, token);
            var supportedSrs = NormalizeSupportedMapSrs(srsResolution.ResolvedSrsName);

            if (string.IsNullOrWhiteSpace(supportedSrs))
            {
                return new SolveResults
                {
                    Status = $"The Spatial Context map helper currently supports EPSG:25832, EPSG:25833, EPSG:27700, EPSG:3857, EPSG:4283, EPSG:7423, EPSG:7844, and EPSG:4326, but the resolved SRS was '{srsResolution.ResolvedSrsName}'. Enter one of those SRS values manually if needed.",
                    MessageLevel = GH_RuntimeMessageLevel.Error
                };
            }

            var boundingBoxText = supportedSrs.Equals("EPSG:4326", StringComparison.OrdinalIgnoreCase)
                ? selection.BoundingBox4326
                : supportedSrs.Equals("EPSG:7423", StringComparison.OrdinalIgnoreCase)
                    ? selection.BoundingBox4326
                : supportedSrs.Equals("EPSG:7844", StringComparison.OrdinalIgnoreCase)
                    ? selection.BoundingBox7844
                : supportedSrs.Equals("EPSG:4283", StringComparison.OrdinalIgnoreCase)
                    ? selection.BoundingBox4283
                : supportedSrs.Equals("EPSG:27700", StringComparison.OrdinalIgnoreCase)
                    ? selection.BoundingBox27700
                : supportedSrs.Equals("EPSG:3857", StringComparison.OrdinalIgnoreCase)
                    ? selection.BoundingBox3857
                : supportedSrs.Equals("EPSG:25833", StringComparison.OrdinalIgnoreCase)
                    ? selection.BoundingBox25833
                    : selection.BoundingBox25832;

            if (string.IsNullOrWhiteSpace(boundingBoxText))
            {
                return new SolveResults
                {
                    Status = "The map selection could not be converted to the requested SRS.",
                    MessageLevel = GH_RuntimeMessageLevel.Error
                };
            }

            if (!RhinoSpatialInputParser.TryParseBoundingBox(boundingBoxText, out var resolvedBoundingBox, out _))
            {
                return new SolveResults
                {
                    Status = "The selected area could not be converted into a reusable spatial context.",
                    MessageLevel = GH_RuntimeMessageLevel.Error
                };
            }

            var spatialContext = RhinoSpatialContextTools.CreateSpatialContext(
                supportedSrs,
                resolvedBoundingBox!,
                TryGetBoundingBox(selection.BoundingBox4326),
                BuildBoundingBoxesBySrs(selection),
                requestData.UseAbsoluteCoordinates) with { StudyId = _studyId };

            return new SolveResults
            {
                SpatialContextText = RhinoSpatialInputParser.SerializeSpatialContext(spatialContext),
                Status = srsResolution.Status,
                MessageLevel = srsResolution.MessageLevel
            };
        }

        private SolveResults ComputeSafe(RequestData requestData, CancellationToken token)
        {
            try
            {
                return SourceSolveDeadline.Run(token, ct => Compute(requestData, ct));
            }
            catch (Exception ex)
            {
                return new SolveResults
                {
                    SpatialContextText = string.Empty,
                    Status = ex.Message,
                    MessageLevel = GH_RuntimeMessageLevel.Error
                };
            }
        }

        private static Dictionary<string, BoundingBox2D> BuildBoundingBoxesBySrs(SpatialContextHelperHost.SpatialContextSelection selection)
        {
            var boundingBoxes = new Dictionary<string, BoundingBox2D>(StringComparer.OrdinalIgnoreCase);
            TryAddBoundingBox(boundingBoxes, "EPSG:4326", selection.BoundingBox4326);
            TryAddBoundingBox(boundingBoxes, "EPSG:7423", selection.BoundingBox4326);
            TryAddBoundingBox(boundingBoxes, "EPSG:25832", selection.BoundingBox25832);
            TryAddBoundingBox(boundingBoxes, "EPSG:25833", selection.BoundingBox25833);
            TryAddBoundingBox(boundingBoxes, "EPSG:27700", selection.BoundingBox27700);
            TryAddBoundingBox(boundingBoxes, "EPSG:3857", selection.BoundingBox3857);
            TryAddBoundingBox(boundingBoxes, "EPSG:4283", selection.BoundingBox4283);
            TryAddBoundingBox(boundingBoxes, "EPSG:7844", selection.BoundingBox7844);
            return boundingBoxes;
        }

        private static void TryAddBoundingBox(Dictionary<string, BoundingBox2D> target, string srsName, string text)
        {
            if (RhinoSpatialInputParser.TryParseBoundingBox(text, out var boundingBox, out _) && boundingBox is not null)
            {
                target[srsName] = boundingBox;
            }
        }

        private static BoundingBox2D? TryGetBoundingBox(string text)
        {
            return RhinoSpatialInputParser.TryParseBoundingBox(text, out var boundingBox, out _) ? boundingBox : null;
        }

        private (string ResolvedSrsName, string Status, GH_RuntimeMessageLevel? MessageLevel) ResolveSrsName(RequestData requestData, CancellationToken token)
        {
            if (!string.IsNullOrWhiteSpace(requestData.RequestedSrs))
            {
                return (requestData.RequestedSrs, string.Empty, null);
            }

            if (string.IsNullOrWhiteSpace(requestData.BaseUrl))
            {
                // The universal default, not a problem: the component works
                // without reference metadata, so this stays a remark and does
                // not paint the component orange. The text remains in Status.
                return (
                    "EPSG:3857",
                    "No project SRS or reference metadata was provided, so Spatial Context is using the global EPSG:3857 fallback. Enter the project SRS for accurate project-coordinate work.",
                    GH_RuntimeMessageLevel.Remark);
            }

            try
            {
                var remote = _remoteReference.TryReadAsync(requestData.BaseUrl,
                    RhinoSpatialInputParser.ParseLayerName(requestData.LayerSelection), token).GetAwaiter().GetResult();
                if (remote is not null)
                {
                    var supported = NormalizeSupportedMapSrs(remote.SrsName);
                    return string.IsNullOrEmpty(supported)
                        ? ("EPSG:3857", "Reference CRS is not supported by the map helper; using EPSG:3857.", GH_RuntimeMessageLevel.Warning)
                        : (supported, string.Empty, null);
                }
            }
            catch (Exception ex)
            { return ("EPSG:3857", "Could not read reference metadata: " + ex.Message, GH_RuntimeMessageLevel.Warning); }

            if (ReferenceSourceMetadataReader.IsLocalSource(requestData.BaseUrl))
            {
                try
                {
                    var metadata = ReferenceSourceMetadataReader.Read(requestData.BaseUrl);
                    var supportedFileSrs = NormalizeSupportedMapSrs(metadata.SrsName);
                    if (!string.IsNullOrWhiteSpace(supportedFileSrs))
                    {
                        return (supportedFileSrs, string.Empty, null);
                    }

                    return (
                        "EPSG:3857",
                        string.IsNullOrWhiteSpace(metadata.SrsName)
                            ? $"The {metadata.SourceKind} reference source does not declare an SRS. Spatial Context is using EPSG:3857 for now; enter the file's SRS manually for accurate placement."
                            : $"The {metadata.SourceKind} reference source declares '{metadata.SrsName}', which the map helper cannot currently use directly. Spatial Context is using EPSG:3857 for now; enter a supported project SRS manually.",
                        GH_RuntimeMessageLevel.Warning);
                }
                catch (Exception exception)
                {
                    return (
                        "EPSG:3857",
                        $"The local reference metadata could not be read ({exception.Message}). Spatial Context is using EPSG:3857; enter the project SRS manually if needed.",
                        GH_RuntimeMessageLevel.Warning);
                }
            }

            var layerName = RhinoSpatialInputParser.ParseLayerName(requestData.LayerSelection);

            if (string.IsNullOrWhiteSpace(layerName))
            {
                var serviceSrs = ResolveReferenceServiceSrs(requestData.BaseUrl, token);
                if (!string.IsNullOrWhiteSpace(serviceSrs))
                {
                    return (serviceSrs, string.Empty, null);
                }

                return (
                    "EPSG:3857",
                    "The reference service did not expose a supported SRS, so Spatial Context is using the global EPSG:3857 fallback. Enter the project SRS manually for accurate project-coordinate work.",
                    GH_RuntimeMessageLevel.Warning);
            }

            try
            {
                var wfsLayers = _wfsClient.LoadLayersAsync(requestData.BaseUrl, token).GetAwaiter().GetResult();
                var wfsLayerInfo = wfsLayers.FirstOrDefault(layer => string.Equals(layer.Name, layerName, StringComparison.OrdinalIgnoreCase));

                if (wfsLayerInfo is not null)
                {
                    var supportedWfsLayerSrs = ResolveSupportedLayerSrs(wfsLayerInfo);

                    if (!string.IsNullOrWhiteSpace(supportedWfsLayerSrs))
                    {
                        return (supportedWfsLayerSrs, string.Empty, null);
                    }

                    return (
                        wfsLayerInfo.DefaultSrs?.Trim() ?? string.Empty,
                        string.Empty,
                        null);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not ServiceLimitException)
            {
                token.ThrowIfCancellationRequested();
            }

            try
            {
                var wmsCapabilities = _wmsClient.LoadCapabilitiesAsync(requestData.BaseUrl, token).GetAwaiter().GetResult();
                var wmsLayerInfo = wmsCapabilities.Layers.FirstOrDefault(layer => string.Equals(layer.Name, layerName, StringComparison.OrdinalIgnoreCase));

                if (wmsLayerInfo is not null)
                {
                    var supportedWmsLayerSrs = ResolveSupportedLayerSrs(wmsLayerInfo);

                    if (!string.IsNullOrWhiteSpace(supportedWmsLayerSrs))
                    {
                        return (supportedWmsLayerSrs, string.Empty, null);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not ServiceLimitException)
            {
                token.ThrowIfCancellationRequested();
            }

            try
            {
                var wcsCapabilities = _wcsClient.LoadCapabilitiesAsync(requestData.BaseUrl, token).GetAwaiter().GetResult();
                var coverage = wcsCapabilities.Coverages.FirstOrDefault(candidate =>
                    string.Equals(candidate.CoverageId, layerName, StringComparison.OrdinalIgnoreCase));
                if (coverage is not null)
                {
                    var description = _wcsClient.LoadCoverageDescriptionAsync(new WcsRequestOptions
                    {
                        BaseUrl = requestData.BaseUrl,
                        DescribeCoverageBaseUrl = wcsCapabilities.DescribeCoverageUrl,
                        CoverageId = coverage.CoverageId,
                        Version = wcsCapabilities.ServiceVersion
                    }, token).GetAwaiter().GetResult();
                    var supportedWcsSrs = NormalizeSupportedMapSrs(description.NativeSrs);
                    if (!string.IsNullOrWhiteSpace(supportedWcsSrs))
                    {
                        return (supportedWcsSrs, string.Empty, null);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not ServiceLimitException)
            {
                token.ThrowIfCancellationRequested();
            }

            return (
                "EPSG:3857",
                "The reference source SRS could not be auto-detected, so Spatial Context is using the global EPSG:3857 fallback. Enter the project SRS manually for accurate project-coordinate work.",
                GH_RuntimeMessageLevel.Warning);
        }

        private static string NormalizeSupportedMapSrs(string srsName)
        {
            var normalized = SpatialReferenceTransform.NormalizeSrs(srsName);
            return SpatialReferenceTransform.IsSupportedSrs(normalized) ? normalized : string.Empty;
        }

        private static string ResolveSupportedLayerSrs(WfsLayerInfo layerInfo)
        {
            var candidates = new List<string>();

            if (!string.IsNullOrWhiteSpace(layerInfo.DefaultSrs))
            {
                candidates.Add(layerInfo.DefaultSrs);
            }

            candidates.AddRange(layerInfo.OtherSrs);
            return ChoosePreferredSupportedSrs(candidates);
        }

        private static string ResolveSupportedLayerSrs(WmsLayerInfo layerInfo)
        {
            return ChoosePreferredSupportedSrs(layerInfo.SupportedSrs);
        }

        private static string ResolveSupportedLayerSrs(IEnumerable<WfsLayerInfo> layerInfos)
        {
            return ChoosePreferredSupportedSrs(layerInfos.SelectMany(GetLayerSrsCandidates));
        }

        private static string ResolveSupportedLayerSrs(IEnumerable<WmsLayerInfo> layerInfos)
        {
            return ChoosePreferredSupportedSrs(layerInfos.SelectMany(layerInfo => layerInfo.SupportedSrs));
        }

        private static IEnumerable<string> GetLayerSrsCandidates(WfsLayerInfo layerInfo)
        {
            if (!string.IsNullOrWhiteSpace(layerInfo.DefaultSrs))
            {
                yield return layerInfo.DefaultSrs;
            }

            foreach (var otherSrs in layerInfo.OtherSrs)
            {
                yield return otherSrs;
            }
        }

        private string ResolveReferenceServiceSrs(string baseUrl, CancellationToken token)
        {
            try
            {
                var wfsLayers = _wfsClient.LoadLayersAsync(baseUrl, token).GetAwaiter().GetResult();
                var supportedWfsSrs = ResolveSupportedLayerSrs(wfsLayers);

                if (!string.IsNullOrWhiteSpace(supportedWfsSrs))
                {
                    return supportedWfsSrs;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not ServiceLimitException)
            {
                token.ThrowIfCancellationRequested();
            }

            try
            {
                var wmsCapabilities = _wmsClient.LoadCapabilitiesAsync(baseUrl, token).GetAwaiter().GetResult();
                var supportedWmsSrs = ResolveSupportedLayerSrs(wmsCapabilities.Layers);

                if (!string.IsNullOrWhiteSpace(supportedWmsSrs))
                {
                    return supportedWmsSrs;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not ServiceLimitException)
            {
                token.ThrowIfCancellationRequested();
            }

            try
            {
                var capabilities = _wcsClient.LoadCapabilitiesAsync(baseUrl, token).GetAwaiter().GetResult();
                var coverage = capabilities.Coverages.FirstOrDefault();
                if (coverage is not null)
                {
                    var description = _wcsClient.LoadCoverageDescriptionAsync(new WcsRequestOptions
                    {
                        BaseUrl = baseUrl,
                        DescribeCoverageBaseUrl = capabilities.DescribeCoverageUrl,
                        CoverageId = coverage.CoverageId,
                        Version = capabilities.ServiceVersion
                    }, token).GetAwaiter().GetResult();
                    return NormalizeSupportedMapSrs(description.NativeSrs);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not ServiceLimitException)
            {
                token.ThrowIfCancellationRequested();
            }

            return string.Empty;
        }

        private static string ChoosePreferredSupportedSrs(IEnumerable<string> candidates)
        {
            string bestSrs = string.Empty;
            var bestRank = int.MinValue;

            foreach (var candidate in candidates)
            {
                var normalized = NormalizeSupportedMapSrs(candidate);
                if (string.IsNullOrWhiteSpace(normalized))
                {
                    continue;
                }

                var rank = GetSupportedSrsRank(normalized);
                if (rank > bestRank)
                {
                    bestRank = rank;
                    bestSrs = normalized;
                }
            }

            return bestSrs;
        }

        private static int GetSupportedSrsRank(string normalizedSrs)
        {
            return normalizedSrs switch
            {
                "EPSG:25832" => 100,
                "EPSG:25833" => 95,
                "EPSG:27700" => 90,
                "EPSG:3857" => 70,
                "EPSG:7844" => 40,
                "EPSG:4283" => 35,
                "EPSG:4326" => 10,
                "EPSG:7423" => 5,
                _ => 0
            };
        }

        private void HandleOpenMap(bool openMap, string? baseUrl, string? layerSelection, string? requestedSrs)
        {
            var identity = string.Join("\n", baseUrl ?? string.Empty, layerSelection ?? string.Empty, requestedSrs ?? string.Empty);
            if (!string.Equals(identity, _mapReferenceIdentity, StringComparison.Ordinal))
            {
                _mapLoadCancellation?.Cancel();
                _mapLoadCancellation?.Dispose();
                _mapLoadCancellation = null;
                _mapReferenceIdentity = identity;
            }
            if (!openMap)
            {
                _lastOpenMapRequest = false;
                return;
            }

            if (_lastOpenMapRequest)
            {
                return;
            }

            _lastOpenMapRequest = true;
            _mapLoadCancellation?.Cancel();
            _mapLoadCancellation?.Dispose();
            _mapLoadCancellation = new CancellationTokenSource();
            var token = _mapLoadCancellation.Token;
            var session = _mapSession;
            _ = Task.Run(() => OpenMapAsync(session, baseUrl, layerSelection, requestedSrs, token));
        }

        private void HandleSelectionChanged(object? sender, SpatialContextHelperHost.SelectionEventArgs e)
        {
            if (e.Session != _mapSession) return;
            Eto.Forms.Application.Instance?.AsyncInvoke(() =>
            {
                var document = OnPingDocument();
                if (e.Session != _mapSession || document is null || e.Selection == _persistedSelection) return;
                _persistedSelection = e.Selection;
                document.ScheduleSolution(1, _ =>
                {
                    if (e.Session == _mapSession && OnPingDocument() == document) ExpireSolution(false);
                });
            });
        }

        private SpatialContextHelperHost.SpatialContextSelection GetActiveSelection() => _persistedSelection;

        private static SpatialContextHelperHost.SpatialContextSelection ReadPersistedSelection(GH_IReader reader)
        {
            var chunk = reader.FindChunk(PersistedSelectionChunk);
            if (chunk is null)
            {
                return new SpatialContextHelperHost.SpatialContextSelection(
                    string.Empty,
                    string.Empty,
                    string.Empty,
                    string.Empty,
                    string.Empty,
                    string.Empty,
                    string.Empty);
            }

            return new SpatialContextHelperHost.SpatialContextSelection(
                ReadChunkString(chunk, BoundingBox4326Key),
                ReadChunkString(chunk, BoundingBox25832Key),
                ReadChunkString(chunk, BoundingBox25833Key),
                ReadChunkString(chunk, BoundingBox27700Key),
                ReadChunkString(chunk, BoundingBox3857Key),
                ReadChunkString(chunk, BoundingBox4283Key),
                ReadChunkString(chunk, BoundingBox7844Key));
        }

        private static string ReadChunkString(GH_IReader chunk, string key)
        {
            return chunk.ItemExists(key) ? chunk.GetString(key) : string.Empty;
        }

        private async Task OpenMapAsync(Guid session, string? baseUrl, string? layerSelection, string? requestedSrs, CancellationToken caller)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(caller);
            deadline.CancelAfter(TimeSpan.FromMinutes(2));
            var token = deadline.Token;
            var persistedSelection = GetActiveSelection();
            var persistedViewBoundingBox = TryGetBoundingBox(persistedSelection.BoundingBox4326);

            try
            {
                if (persistedSelection.HasSelection && persistedViewBoundingBox is not null)
                {
                    token.ThrowIfCancellationRequested();
                    SpatialContextHelperHost.OpenInBrowser(
                            session,
                            persistedViewBoundingBox,
                            NormalizeSupportedMapSrs(requestedSrs ?? string.Empty),
                            persistedSelection);
                    return;
                }

                var (initialMapView, preferredSrs) = await ResolveInitialMapContextAsync(baseUrl, layerSelection, requestedSrs, token);

                token.ThrowIfCancellationRequested();
                var latestSelection = GetActiveSelection();
                var latestBounds = TryGetBoundingBox(latestSelection.BoundingBox4326);
                if (latestSelection.HasSelection && latestBounds is not null)
                {
                    SpatialContextHelperHost.OpenInBrowser(session, latestBounds, NormalizeSupportedMapSrs(requestedSrs ?? string.Empty), latestSelection);
                    return;
                }
                SpatialContextHelperHost.OpenInBrowser(
                    session,
                    initialMapView,
                    preferredSrs,
                    null);
            }
            catch (OperationCanceledException)
            {
                if (!caller.IsCancellationRequested) ReportMapLoadError("Map reference loading exceeded its two-minute operation limit.", caller);
            }
            catch (ServiceLimitException ex) { ReportMapLoadError(ex.Message, caller); }
            catch (Exception)
            {
                if (token.IsCancellationRequested) return;
                var latestSelection = GetActiveSelection();
                var latestBounds = TryGetBoundingBox(latestSelection.BoundingBox4326);
                SpatialContextHelperHost.OpenInBrowser(session, latestBounds, NormalizeSupportedMapSrs(requestedSrs ?? string.Empty),
                    latestSelection.HasSelection ? latestSelection : null);
            }
        }

        private void ReportMapLoadError(string message, CancellationToken caller)
        {
            Eto.Forms.Application.Instance?.AsyncInvoke(() =>
            {
                if (!caller.IsCancellationRequested && OnPingDocument() is not null)
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Error, message);
            });
        }

        private async Task<(BoundingBox2D? InitialViewBoundingBox4326, string PreferredSrs)> ResolveInitialMapContextAsync(string? baseUrl, string? layerSelection, string? requestedSrs, CancellationToken token)
        {
            var normalizedRequestedSrs = NormalizeSupportedMapSrs(requestedSrs ?? string.Empty);

            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                return (null, normalizedRequestedSrs);
            }

            try
            {
                var remote = await _remoteReference.TryReadAsync(baseUrl, RhinoSpatialInputParser.ParseLayerName(layerSelection ?? string.Empty), token);
                if (remote is not null)
                    return (remote.Wgs84BoundingBox, string.IsNullOrWhiteSpace(normalizedRequestedSrs)
                        ? NormalizeSupportedMapSrs(remote.SrsName) : normalizedRequestedSrs);
            }
            catch { return (null, normalizedRequestedSrs); }

            if (ReferenceSourceMetadataReader.IsLocalSource(baseUrl))
            {
                try
                {
                    var metadata = ReferenceSourceMetadataReader.Read(baseUrl, normalizedRequestedSrs);
                    return (
                        metadata.Wgs84BoundingBox,
                        string.IsNullOrWhiteSpace(normalizedRequestedSrs)
                            ? NormalizeSupportedMapSrs(metadata.SrsName)
                            : normalizedRequestedSrs);
                }
                catch
                {
                    return (null, normalizedRequestedSrs);
                }
            }

            var layerName = RhinoSpatialInputParser.ParseLayerName(layerSelection ?? string.Empty);

            if (string.IsNullOrWhiteSpace(layerName))
            {
                var wfsServiceContext = await TryResolveWfsServiceMapContextAsync(baseUrl, token);
                if (wfsServiceContext is not null)
                {
                    return (
                        wfsServiceContext.Value.Wgs84BoundingBox,
                        string.IsNullOrWhiteSpace(normalizedRequestedSrs)
                            ? wfsServiceContext.Value.PreferredSrs
                            : normalizedRequestedSrs);
                }

                var wmsServiceContext = await TryResolveWmsServiceMapContextAsync(baseUrl, token);
                if (wmsServiceContext is not null)
                {
                    return (
                        wmsServiceContext.Value.Wgs84BoundingBox,
                        string.IsNullOrWhiteSpace(normalizedRequestedSrs)
                            ? wmsServiceContext.Value.PreferredSrs
                            : normalizedRequestedSrs);
                }

                var wcsServiceContext = await TryResolveWcsServiceMapContextAsync(baseUrl, token);
                if (wcsServiceContext is not null)
                {
                    return (
                        wcsServiceContext.Value.Wgs84BoundingBox,
                        string.IsNullOrWhiteSpace(normalizedRequestedSrs)
                            ? wcsServiceContext.Value.PreferredSrs
                            : normalizedRequestedSrs);
                }

                return (null, normalizedRequestedSrs);
            }

            if (!string.IsNullOrWhiteSpace(normalizedRequestedSrs))
            {
                var wfsLayerInfo = await TryResolveWfsLayerInfoAsync(baseUrl, layerName, token);
                if (wfsLayerInfo is not null)
                {
                    return (wfsLayerInfo.Wgs84BoundingBox, normalizedRequestedSrs);
                }

                var wmsLayerInfo = await TryResolveWmsLayerInfoAsync(baseUrl, layerName, token);
                if (wmsLayerInfo is not null)
                {
                    return (wmsLayerInfo.Wgs84BoundingBox, normalizedRequestedSrs);
                }

                var wcsCoverageContext = await TryResolveWcsCoverageMapContextAsync(baseUrl, layerName, token);
                return (wcsCoverageContext?.Wgs84BoundingBox, normalizedRequestedSrs);
            }

            var resolvedWfsLayerInfo = await TryResolveWfsLayerInfoAsync(baseUrl, layerName, token);
            if (resolvedWfsLayerInfo is not null)
            {
                return (
                    resolvedWfsLayerInfo.Wgs84BoundingBox,
                    ResolveSupportedLayerSrs(resolvedWfsLayerInfo));
            }

            var resolvedWmsLayerInfo = await TryResolveWmsLayerInfoAsync(baseUrl, layerName, token);
            if (resolvedWmsLayerInfo is not null)
            {
                return (
                    resolvedWmsLayerInfo.Wgs84BoundingBox,
                    ResolveSupportedLayerSrs(resolvedWmsLayerInfo));
            }

            var resolvedWcsContext = await TryResolveWcsCoverageMapContextAsync(baseUrl, layerName, token);
            return resolvedWcsContext ?? (null, string.Empty);
        }

        private async Task<WfsLayerInfo?> TryResolveWfsLayerInfoAsync(string baseUrl, string layerName, CancellationToken token)
        {
            try
            {
                var layers = await _wfsClient.LoadLayersAsync(baseUrl, token);
                return layers.FirstOrDefault(layer => string.Equals(layer.Name, layerName, StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not ServiceLimitException)
            {
                token.ThrowIfCancellationRequested();
                return null;
            }
        }

        private async Task<WmsLayerInfo?> TryResolveWmsLayerInfoAsync(string baseUrl, string layerName, CancellationToken token)
        {
            try
            {
                var capabilities = await _wmsClient.LoadCapabilitiesAsync(baseUrl, token);
                return capabilities.Layers.FirstOrDefault(layer => string.Equals(layer.Name, layerName, StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not ServiceLimitException)
            {
                token.ThrowIfCancellationRequested();
                return null;
            }
        }

        private async Task<(BoundingBox2D? Wgs84BoundingBox, string PreferredSrs)?> TryResolveWcsCoverageMapContextAsync(
            string baseUrl,
            string coverageId, CancellationToken token)
        {
            try
            {
                var capabilities = await _wcsClient.LoadCapabilitiesAsync(baseUrl, token);
                var coverage = capabilities.Coverages.FirstOrDefault(candidate =>
                    string.Equals(candidate.CoverageId, coverageId, StringComparison.OrdinalIgnoreCase));
                if (coverage is null)
                {
                    return null;
                }

                var description = await TryLoadWcsCoverageDescriptionAsync(baseUrl, capabilities, coverage.CoverageId, token);
                var wgs84BoundingBox = coverage.Wgs84BoundingBox;
                if (wgs84BoundingBox is null &&
                    description is not null &&
                    ReferenceSourceMetadataReader.TryTransformBoundsToWgs84(
                        description.NativeSrs,
                        description.NativeBoundingBox,
                        out var transformedBounds))
                {
                    wgs84BoundingBox = transformedBounds;
                }

                return (wgs84BoundingBox, NormalizeSupportedMapSrs(description?.NativeSrs ?? string.Empty));
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not ServiceLimitException)
            {
                token.ThrowIfCancellationRequested();
                return null;
            }
        }

        private async Task<(BoundingBox2D? Wgs84BoundingBox, string PreferredSrs)?> TryResolveWfsServiceMapContextAsync(string baseUrl, CancellationToken token)
        {
            try
            {
                var layers = await _wfsClient.LoadLayersAsync(baseUrl, token);
                if (layers.Count == 0)
                {
                    return null;
                }

                return (
                    CombineBoundingBoxes(layers.Select(layer => layer.Wgs84BoundingBox)),
                    ResolveSupportedLayerSrs(layers));
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not ServiceLimitException)
            {
                token.ThrowIfCancellationRequested();
                return null;
            }
        }

        private async Task<(BoundingBox2D? Wgs84BoundingBox, string PreferredSrs)?> TryResolveWmsServiceMapContextAsync(string baseUrl, CancellationToken token)
        {
            try
            {
                var capabilities = await _wmsClient.LoadCapabilitiesAsync(baseUrl, token);
                if (capabilities.Layers.Count == 0)
                {
                    return null;
                }

                return (
                    CombineBoundingBoxes(capabilities.Layers.Select(layer => layer.Wgs84BoundingBox)),
                    ResolveSupportedLayerSrs(capabilities.Layers));
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not ServiceLimitException)
            {
                token.ThrowIfCancellationRequested();
                return null;
            }
        }

        private async Task<(BoundingBox2D? Wgs84BoundingBox, string PreferredSrs)?> TryResolveWcsServiceMapContextAsync(string baseUrl, CancellationToken token)
        {
            try
            {
                var capabilities = await _wcsClient.LoadCapabilitiesAsync(baseUrl, token);
                if (capabilities.Coverages.Count == 0)
                {
                    return null;
                }

                var firstCoverage = capabilities.Coverages.FirstOrDefault();
                var description = firstCoverage is null
                    ? null
                    : await TryLoadWcsCoverageDescriptionAsync(baseUrl, capabilities, firstCoverage.CoverageId, token);
                var wgs84BoundingBox = CombineBoundingBoxes(capabilities.Coverages.Select(coverage => coverage.Wgs84BoundingBox));
                if (wgs84BoundingBox is null &&
                    description is not null &&
                    ReferenceSourceMetadataReader.TryTransformBoundsToWgs84(
                        description.NativeSrs,
                        description.NativeBoundingBox,
                        out var transformedBounds))
                {
                    wgs84BoundingBox = transformedBounds;
                }

                return (
                    wgs84BoundingBox,
                    NormalizeSupportedMapSrs(description?.NativeSrs ?? string.Empty));
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not ServiceLimitException)
            {
                token.ThrowIfCancellationRequested();
                return null;
            }
        }

        private async Task<WcsCoverageDescription?> TryLoadWcsCoverageDescriptionAsync(
            string baseUrl,
            WcsCapabilitiesInfo capabilities,
            string coverageId, CancellationToken token)
        {
            try
            {
                var description = await _wcsClient.LoadCoverageDescriptionAsync(new WcsRequestOptions
                {
                    BaseUrl = baseUrl,
                    DescribeCoverageBaseUrl = capabilities.DescribeCoverageUrl,
                    CoverageId = coverageId,
                    Version = capabilities.ServiceVersion
                }, token);
                return description;
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not ServiceLimitException)
            {
                token.ThrowIfCancellationRequested();
                return null;
            }
        }

        private static BoundingBox2D? CombineBoundingBoxes(IEnumerable<BoundingBox2D?> boundingBoxes)
        {
            BoundingBox2D? combined = null;

            foreach (var boundingBox in boundingBoxes)
            {
                if (boundingBox is null)
                {
                    continue;
                }

                combined = combined is null
                    ? boundingBox
                    : new BoundingBox2D(
                        Math.Min(combined.MinX, boundingBox.MinX),
                        Math.Min(combined.MinY, boundingBox.MinY),
                        Math.Max(combined.MaxX, boundingBox.MaxX),
                        Math.Max(combined.MaxY, boundingBox.MaxY));
            }

            return combined;
        }
    }
}
