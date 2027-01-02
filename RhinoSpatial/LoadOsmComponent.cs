using System.Threading;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;
using RhinoSpatial.Core;

namespace RhinoSpatial
{
    public class LoadOsmComponent : GH_TaskCapableComponent<LoadOsmComponent.SolveResults>
    {
        // The default client constructor shares the static tile caches across components.
        private readonly OsmTileClient _tileClient = new();
        private readonly OsmEnrichmentClient _enrichmentClient = new();
        private readonly OsmPlanCache _roadPlan = new();
        private readonly OsmPlanCache _waterPlan = new();
        private const double CachedMatchCoverage = 0.9;
        private int _progressVersion;

        public class SolveResults
        {
            public GH_Structure<GH_Brep> Buildings { get; init; } = new();

            public GH_Structure<IGH_GeometricGoo> Roads { get; init; } = new();

            public GH_Structure<IGH_GeometricGoo> Water { get; init; } = new();

            public GH_Structure<IGH_GeometricGoo> Green { get; init; } = new();

            public GH_Structure<IGH_GeometricGoo> Rail { get; init; } = new();

            public GH_Structure<GH_Curve> PlanCurves { get; init; } = new();

            public GH_Structure<GH_String> Attributes { get; init; } = new();

            internal IReadOnlyList<OsmMetadataRecord> Metadata { get; init; } = Array.Empty<OsmMetadataRecord>();

            public string Status { get; init; } = string.Empty;

            public GH_RuntimeMessageLevel? MessageLevel { get; init; }

            internal SolveTimings Timings { get; set; } = new();
        }

        internal sealed class SolveTimings
        {
            internal long InputMilliseconds { get; set; }
            internal long ComputeMilliseconds { get; set; }
            internal long MetadataMilliseconds { get; set; }
            internal long OutputMilliseconds { get; set; }
            internal long TotalMilliseconds => InputMilliseconds + ComputeMilliseconds + OutputMilliseconds;
        }

        private sealed class RequestData
        {
            internal SolveTimings Timings { get; } = new();

            public string BaseUrl { get; init; } = string.Empty;

            public SpatialContext2D SpatialContext { get; init; } = null!;

            public bool IncludeBuildings { get; init; }

            public bool IncludeRoads { get; init; }

            public bool IncludeWater { get; init; }

            public bool IncludeGreen { get; init; }

            public bool IncludeRail { get; init; }

            public bool IncludePlanCurves { get; init; }

            public bool IncludeAttributeTree { get; init; }
        }

        public LoadOsmComponent()
            : base("Load OSM", "Load OSM",
                "Load curated, study-oriented OSM context aligned to the shared RhinoSpatial spatial context.",
                "RhinoSpatial", "Sources")
        {
            NormalizeInputConfiguration();
        }

        public override GH_Exposure Exposure => GH_Exposure.last;

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
            pManager.AddTextParameter("OSM Service URL", "OSM URL", "Optional tile source: a TileJSON URL or a {z}/{x}/{y} tile URL template. Leave empty to use the built-in OpenFreeMap source.", GH_ParamAccess.item);
            pManager.AddTextParameter("Spatial Context", "Spatial Context", "Shared RhinoSpatial spatial context.", GH_ParamAccess.item);
            pManager.AddBooleanParameter("Buildings", "Buildings", "Include OSM building massing geometry.", GH_ParamAccess.item, true);
            pManager.AddBooleanParameter("Road", "Road", "Include major street and road study surfaces.", GH_ParamAccess.item, true);
            pManager.AddBooleanParameter("Water", "Water", "Include water area and waterway context.", GH_ParamAccess.item, false);
            pManager.AddBooleanParameter("Green", "Green", "Include merged green and landscape context.", GH_ParamAccess.item, false);
            pManager.AddBooleanParameter("Rail", "Rail", "Include rail corridor context.", GH_ParamAccess.item, false);
            pManager.AddBooleanParameter("Plan Curves", "Plan Curves", "Output flat 2D source boundaries and centerlines at one shared plan elevation.", GH_ParamAccess.item, false);
            pManager.AddBooleanParameter("Attribute Tree", "Attribute Tree", "Output curated OSM attributes as a text tree aligned with the geometry branches.", GH_ParamAccess.item, false);
        }

        public override void AddedToDocument(GH_Document document)
        {
            base.AddedToDocument(document);
            NormalizeInputConfiguration();
        }

        public override bool Read(GH_IO.Serialization.GH_IReader reader)
        {
            const int legacyInputCount = 7;
            const int legacyOutputCount = 6;
            // Grasshopper reads fixed ports by index. Restore the published layout
            // while reading its archive so existing parameter IDs and wires survive.
            var legacyLayout = Params.Input.Count == 9 && Params.Output.Count == 8
                && Enumerable.Range(0, legacyInputCount).All(index => reader.ChunkExists("param_input", index))
                && Enumerable.Range(0, legacyOutputCount).All(index => reader.ChunkExists("param_output", index))
                && !reader.ChunkExists("param_input", 7) && !reader.ChunkExists("param_input", 8)
                && !reader.ChunkExists("param_output", 6) && !reader.ChunkExists("param_output", 7);
            if (!legacyLayout)
            {
                var current = base.Read(reader);
                NormalizeInputConfiguration();
                return current;
            }

            var inputs = Params.Input.Skip(legacyInputCount).ToArray();
            var outputs = Params.Output.Skip(legacyOutputCount).ToArray();
            foreach (var input in inputs)
                Params.UnregisterInputParameter(input, true);
            foreach (var output in outputs)
                Params.UnregisterOutputParameter(output, true);
            try
            {
                return base.Read(reader);
            }
            finally
            {
                foreach (var input in inputs)
                    Params.RegisterInputParam(input);
                foreach (var output in outputs)
                    Params.RegisterOutputParam(output);
                NormalizeInputConfiguration();
                Params.OnParametersChanged();
            }
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddBrepParameter("Buildings", "Buildings", "Study-oriented OSM building geometry.", GH_ParamAccess.tree);
            pManager.AddGeometryParameter("Road", "Road", "Curated OSM road context.", GH_ParamAccess.tree);
            pManager.AddGeometryParameter("Water", "Water", "Curated OSM water context.", GH_ParamAccess.tree);
            pManager.AddGeometryParameter("Green", "Green", "Merged OSM green/open landscape context.", GH_ParamAccess.tree);
            pManager.AddGeometryParameter("Rail", "Rail", "Curated OSM rail context.", GH_ParamAccess.tree);
            pManager.AddTextParameter("Status", "Status", "Status information from the OSM loader.", GH_ParamAccess.item);
            pManager.AddCurveParameter("Plan Curves", "Plan Curves", "Flat 2D OSM source boundaries and centerlines at a shared plan elevation; empty unless enabled.", GH_ParamAccess.tree);
            pManager.AddTextParameter("Attributes", "Attributes", "Curated OSM attributes aligned with geometry output branches; empty unless enabled.", GH_ParamAccess.tree);
        }

        protected override void SolveInstance(IGH_DataAccess dataAccess)
        {
            var inputTimer = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                if (!TryGetRequestData(dataAccess, out var requestData))
                {
                    return;
                }
                requestData.Timings.InputMilliseconds = inputTimer.ElapsedMilliseconds;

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

                var timings = result.Timings;
                if (!ReferenceEquals(timings, requestData.Timings))
                {
                    timings.InputMilliseconds += requestData.Timings.InputMilliseconds;
                }

                var outputTimer = System.Diagnostics.Stopwatch.StartNew();
                var scale = RhinoSpatialModelUnits.OutputScale(requestData.SpatialContext);
                var buildings = RhinoSpatialModelUnits.Tree(result.Buildings, scale);
                var roads = RhinoSpatialModelUnits.Tree(result.Roads, scale);
                var water = RhinoSpatialModelUnits.Tree(result.Water, scale);
                var green = RhinoSpatialModelUnits.Tree(result.Green, scale);
                var rail = RhinoSpatialModelUnits.Tree(result.Rail, scale);
                var planCurves = RhinoSpatialModelUnits.Tree(result.PlanCurves, scale);
                RhinoSpatialOsmMetadata.Attach(result.Metadata, buildings, roads, water, green, rail, planCurves);
                dataAccess.SetDataTree(0, buildings);
                dataAccess.SetDataTree(1, roads);
                dataAccess.SetDataTree(2, water);
                dataAccess.SetDataTree(3, green);
                dataAccess.SetDataTree(4, rail);
                dataAccess.SetDataTree(6, planCurves);
                dataAccess.SetDataTree(7, result.Attributes);
                timings.OutputMilliseconds = outputTimer.ElapsedMilliseconds;
                var outputNote = $"output: {timings.OutputMilliseconds} ms; measured total: {timings.TotalMilliseconds} ms.";
                var status = string.IsNullOrWhiteSpace(result.Status) ? outputNote : $"{result.Status} {outputNote}";
                if (!string.IsNullOrWhiteSpace(status) && result.MessageLevel.HasValue)
                {
                    AddRuntimeMessage(result.MessageLevel.Value, status);
                }
                dataAccess.SetData(5, status);
            }
            catch (Exception ex)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, ex.Message);
            }
        }

        public override void BakeGeometry(Rhino.RhinoDoc doc, List<Guid> objIds)
        {
            base.BakeGeometry(doc, objIds);
            CopyOsmUserStrings(doc, objIds);
        }

        public override void BakeGeometry(Rhino.RhinoDoc doc, Rhino.DocObjects.ObjectAttributes att, List<Guid> objIds)
        {
            base.BakeGeometry(doc, att, objIds);
            CopyOsmUserStrings(doc, objIds);
        }

        private static void CopyOsmUserStrings(Rhino.RhinoDoc doc, IEnumerable<Guid> objIds)
        {
            foreach (var id in objIds)
            {
                var item = doc.Objects.FindId(id);
                if (item?.Geometry is null) continue;
                var changed = false;
                var userStrings = item.Geometry.GetUserStrings();
                foreach (var keyObject in userStrings)
                {
                    if (keyObject is not string key || !key.StartsWith(RhinoSpatialOsmMetadata.KeyPrefix, StringComparison.Ordinal)) continue;
                    var value = userStrings[key];
                    if (!item.Attributes.SetUserString(key, value))
                        throw new InvalidOperationException($"OSM metadata '{key}' could not be preserved while baking.");
                    changed = true;
                }
                if (changed) item.CommitChanges();
            }
        }

        protected override System.Drawing.Bitmap? Icon => IconLoader.Load("RhinoSpatial.Resources.LoadOSM.png");

        public override Guid ComponentGuid => new Guid("e46bdb4f-3dd1-4cc8-bb32-83076f2a30b3");

        private bool TryGetRequestData(IGH_DataAccess dataAccess, out RequestData requestData)
        {
            requestData = new RequestData();

            string? baseUrl = null;
            string? spatialContextText = null;
            var buildingsInput = true;
            var roadsInput = true;
            var waterInput = false;
            var greenInput = false;
            var railInput = false;
            var planCurvesInput = false;
            var attributeTreeInput = false;

            dataAccess.GetData(0, ref baseUrl);
            dataAccess.GetData(1, ref spatialContextText);
            dataAccess.GetData(2, ref buildingsInput);
            dataAccess.GetData(3, ref roadsInput);
            dataAccess.GetData(4, ref waterInput);
            dataAccess.GetData(5, ref greenInput);
            dataAccess.GetData(6, ref railInput);
            dataAccess.GetData(7, ref planCurvesInput);
            dataAccess.GetData(8, ref attributeTreeInput);

            var includeBuildings = buildingsInput;
            var includeRoads = roadsInput;
            var includeWater = waterInput;
            var includeGreen = greenInput;
            var includeRail = railInput;

            var recoveredLegacyContextOrder = false;
            SpatialContext2D spatialContext;
            string spatialContextError;

            if (RhinoSpatialInputParser.TryGetRequiredSpatialContext(spatialContextText, out spatialContext, out spatialContextError))
            {
                // Current layout, nothing to do.
            }
            else if (TryGetLegacySpatialContext(baseUrl, out var legacySpatialContext))
            {
                spatialContext = legacySpatialContext;
                recoveredLegacyContextOrder = true;

                if (TryParseBooleanText(spatialContextText, out var legacyBuildings))
                {
                    includeBuildings = legacyBuildings;
                    includeRoads = buildingsInput;
                    includeWater = roadsInput;
                    includeGreen = waterInput;
                    includeRail = greenInput;
                }
            }
            else
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, spatialContextError);
                return false;
            }

            if (!includeBuildings && !includeRoads && !includeWater && !includeGreen && !includeRail)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Enable at least one OSM context group to load study geometry.");
                return false;
            }

            if (recoveredLegacyContextOrder)
            {
                AddRuntimeMessage(
                    GH_RuntimeMessageLevel.Remark,
                    "Recovered Load OSM from an older input layout. Replacing the component once will remove this compatibility fallback.");

                baseUrl = null;
                planCurvesInput = false;
                attributeTreeInput = false;
            }

            requestData = new RequestData
            {
                BaseUrl = ResolveBaseUrl(baseUrl),
                SpatialContext = spatialContext,
                IncludeBuildings = includeBuildings,
                IncludeRoads = includeRoads,
                IncludeWater = includeWater,
                IncludeGreen = includeGreen,
                IncludeRail = includeRail,
                IncludePlanCurves = planCurvesInput,
                IncludeAttributeTree = attributeTreeInput
            };

            return true;
        }

        private SolveResults Compute(RequestData requestData, CancellationToken token, Action<string> progress)
        {
            if (!RhinoSpatialContextTools.TryResolveBoundingBoxForSrs(
                    requestData.SpatialContext,
                    "EPSG:4326",
                    out var queryBoundingBox,
                    out _))
            {
                return new SolveResults
                {
                    Status = "The Spatial Context could not provide a usable EPSG:4326 bounding box for the OSM query.",
                    MessageLevel = GH_RuntimeMessageLevel.Error
                };
            }

            // The map helper can persist a world-copy longitude (for example
            // -216° instead of 143°). Use the same ordinary interval for tile
            // selection, clipping and enrichment, then align the output branch
            // with the resolved context before transforming geometry.
            var contextBoundingBox = queryBoundingBox;
            queryBoundingBox = OsmLongitudeInterval.Normalize(queryBoundingBox);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var layerFilter = new HashSet<string>(StringComparer.Ordinal);
            if (requestData.IncludeBuildings) layerFilter.Add("building");
            if (requestData.IncludeRoads || requestData.IncludeRail) layerFilter.Add("transportation");
            if (requestData.IncludeWater) layerFilter.Add("water");
            if (requestData.IncludeGreen) layerFilter.Add("landcover");
            var load = _tileClient.LoadTilesAsync(new OsmTileRequestOptions
            {
                SourceUrl = requestData.BaseUrl,
                BoundingBox4326 = queryBoundingBox
            }, layerFilter, progress, token).GetAwaiter().GetResult();
            var dataSet = OsmTileMapping.Map(load, new OsmTileMapOptions
            {
                BoundingBox4326 = queryBoundingBox,
                IncludeBuildings = requestData.IncludeBuildings,
                IncludeRoads = requestData.IncludeRoads,
                IncludeWater = requestData.IncludeWater,
                IncludeGreen = requestData.IncludeGreen,
                IncludeRail = requestData.IncludeRail
            }, null, token);

            long enrichmentMilliseconds = 0;
            if (requestData.IncludeBuildings && dataSet.Buildings.Count > 0)
            {
                progress("OSM: attribute enrichment");
                var enrichmentTimer = System.Diagnostics.Stopwatch.StartNew();
                dataSet = Enrich(dataSet, queryBoundingBox, token);
                enrichmentMilliseconds = enrichmentTimer.ElapsedMilliseconds;
            }

            var outputShift = OsmLongitudeInterval.ResolveOutputShift(
                requestData.SpatialContext, contextBoundingBox, queryBoundingBox);
            dataSet = OsmLongitudeInterval.ShiftGeometry(dataSet, outputShift);
            var dataMilliseconds = timer.ElapsedMilliseconds;
            timer.Restart();
            // The tile client enforces its own network deadline; geometry gets a
            // separate budget so a slow union cannot masquerade as a network timeout.
            return SourceSolveDeadline.Run(token,
                ct => SolveGeometry(requestData, dataSet, load, dataMilliseconds, enrichmentMilliseconds, timer, ct, progress),
                "OSM geometry processing");
        }

        // Optional attribute enrichment: full-tag OSM ways matched geometrically
        // to the tile footprints. A timeout can use bounded cached responses;
        // other failures keep the tile-only data with a remark. User cancellation
        // still propagates.
        private OsmDataSet Enrich(OsmDataSet dataSet, BoundingBox2D queryBoundingBox, CancellationToken token)
        {
            try
            {
                var enrichment = _enrichmentClient.LoadWaysWithFallbackAsync(queryBoundingBox, token).GetAwaiter().GetResult();
                var matches = enrichment.UsedCachedFallback
                    ? OsmBuildingEnrichment.MatchFootprints(dataSet.Buildings, enrichment.Ways, token,
                        CachedMatchCoverage, queryBoundingBox)
                    : OsmBuildingEnrichment.MatchFootprints(dataSet.Buildings, enrichment.Ways, token,
                        studyBox: queryBoundingBox);
                if (enrichment.UsedCachedFallback)
                {
                    var geometricMatched = matches.Count(match => match is not null);
                    if (geometricMatched == 0)
                        return AppendStatusNote(dataSet,
                            "OSM attribute enrichment timed out; no cached enrichment matched the current footprints; using tile data only.");
                    var total = dataSet.Buildings.Count;
                    var usableMatched = matches.Count(match => match is not null &&
                        !OsmBuildingEnrichment.IsUnderground(match.Tags));
                    var note = $"OSM attribute enrichment timed out; cached responses from {enrichment.CachedFiles} response(s) provided {usableMatched}/{total} usable building match(es)";
                    if (usableMatched < total) note += "; buildings without a usable match keep tile data";
                    dataSet = AppendStatusNote(dataSet, note + ".");
                }
                dataSet = dataSet with
                {
                    Metrics = dataSet.Metrics with
                    {
                        HttpRequestsStarted = dataSet.Metrics.HttpRequestsStarted + enrichment.HttpRequests,
                        ResponseBytes = dataSet.Metrics.ResponseBytes + enrichment.ResponseBytes
                    }
                };
                return OsmBuildingEnrichment.Apply(dataSet, matches, out _, out _, out _,
                    enrichment.UsedCachedFallback ? "Cached OSM attribute enrichment" : null,
                    allowUndergroundFilter: !enrichment.UsedCachedFallback);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                var reason = ex switch
                {
                    TimeoutException => "timed out",
                    ServiceLimitException => "exceeded its size limit",
                    System.Net.Http.HttpRequestException http when http.StatusCode is { } code => $"returned HTTP {(int)code}",
                    System.Net.Http.HttpRequestException => "could not reach the server",
                    System.IO.InvalidDataException => "returned unusable data",
                    System.Text.Json.JsonException => "returned unusable data",
                    _ => "failed"
                };
                return AppendStatusNote(dataSet, $"OSM attribute enrichment {reason}; using tile data only.");
            }
        }

        private static bool IsCacheWarning(string? diagnostic) =>
            diagnostic is not null && (diagnostic.StartsWith("not stored", StringComparison.Ordinal) ||
                diagnostic.StartsWith("bypassed", StringComparison.Ordinal) ||
                diagnostic.StartsWith("key suppressed", StringComparison.Ordinal));

        private static OsmDataSet AppendStatusNote(OsmDataSet dataSet, string note) =>
            dataSet with
            {
                StatusNote = string.IsNullOrWhiteSpace(dataSet.StatusNote) ? note : $"{dataSet.StatusNote} {note}"
            };

        private SolveResults SolveGeometry(RequestData requestData, OsmDataSet dataSet, OsmTileLoadResult load,
            long dataMilliseconds, long enrichmentMilliseconds, System.Diagnostics.Stopwatch timer, CancellationToken token, Action<string> progress)
        {
            var geometryFailures = 0;
            var geometryNotes = new System.Collections.Generic.List<string>();
            var geometryRemarkCount = 0;
            var geometryRemarkNotes = new System.Collections.Generic.List<string>();
            void ReportGeometry(string message) { geometryFailures++; if (geometryNotes.Count < 4) geometryNotes.Add(message); }
            void ReportGeometryRemark(string message) { geometryRemarkCount++; if (geometryRemarkNotes.Count < 4) geometryRemarkNotes.Add(message); }
            progress("OSM: building geometry");
            var buildingTree = requestData.IncludeBuildings
                ? RhinoSpatialOsmOutputBuilder.BuildBuildingTree(dataSet.Buildings, requestData.SpatialContext, token, ReportGeometry, ReportGeometryRemark)
                : new GH_Structure<GH_Brep>();
            var topology = new OsmGeometryProcessor(progress: progress);
            var complete = dataSet.UnavailableCategories.Count == 0 && dataSet.CachedCategories.Count == 0;
            progress("OSM: road geometry");
            var roadTree = requestData.IncludeRoads
                ? RhinoSpatialOsmOutputBuilder.BuildRoadTreePrepared(dataSet.Roads, requestData.SpatialContext, token, ReportGeometry, topology, complete ? _roadPlan : null)
                : new GH_Structure<IGH_GeometricGoo>();
            progress("OSM: water geometry");
            var waterTree = requestData.IncludeWater
                ? RhinoSpatialOsmOutputBuilder.BuildWaterTreePrepared(dataSet.WaterAreas, requestData.SpatialContext, token, ReportGeometry, topology, complete ? _waterPlan : null, ReportGeometryRemark)
                : new GH_Structure<IGH_GeometricGoo>();
            var roadCacheDiagnostic = requestData.IncludeRoads
                ? complete ? _roadPlan.LastDiagnostic : "bypassed: unavailable or cached source categories"
                : null;
            var waterCacheDiagnostic = requestData.IncludeWater
                ? complete ? _waterPlan.LastDiagnostic : "bypassed: unavailable or cached source categories"
                : null;
            progress("OSM: green geometry");
            var greenTree = requestData.IncludeGreen
                ? RhinoSpatialOsmOutputBuilder.BuildGreenTree(dataSet.GreenAreas, requestData.SpatialContext, token, ReportGeometry, ReportGeometryRemark)
                : new GH_Structure<IGH_GeometricGoo>();
            progress("OSM: rail geometry");
            var railTree = requestData.IncludeRail
                ? RhinoSpatialOsmOutputBuilder.BuildRailTree(dataSet.Rails, requestData.SpatialContext, token)
                : new GH_Structure<IGH_GeometricGoo>();
            progress("OSM: plan curves");
            var planCurveTree = requestData.IncludePlanCurves
                ? RhinoSpatialOsmOutputBuilder.BuildPlanCurveTree(dataSet, requestData.SpatialContext, token, ReportGeometry)
                : new GH_Structure<GH_Curve>();
            var geometryMilliseconds = timer.ElapsedMilliseconds;
            var metadataTimer = System.Diagnostics.Stopwatch.StartNew();
            var metadata = RhinoSpatialOsmMetadata.CreateRecords(dataSet, buildingTree, roadTree, waterTree, greenTree, railTree, planCurveTree);
            var attributeTree = requestData.IncludeAttributeTree
                ? RhinoSpatialOsmMetadata.BuildAttributeTree(metadata)
                : new GH_Structure<GH_String>();
            requestData.Timings.MetadataMilliseconds = metadataTimer.ElapsedMilliseconds;

            if (geometryRemarkCount > 0)
            {
                var remarkNote = string.Join("; ", geometryRemarkNotes);
                if (geometryRemarkCount > geometryRemarkNotes.Count)
                    remarkNote += $"; {geometryRemarkCount - geometryRemarkNotes.Count} additional repaired feature(s)";
                dataSet = AppendStatusNote(dataSet, remarkNote + ".");
            }

            var totalFeatureCount =
                dataSet.Buildings.Count +
                dataSet.Roads.Count +
                dataSet.WaterAreas.Count +
                dataSet.GreenAreas.Count +
                dataSet.Rails.Count;

            var metrics = dataSet.Metrics;
            var sourceNote = $"Source: {HostOf(load.TemplateUrl)}, z{load.Zoom}, {load.Tiles.Count} tile(s)";
            var timingNote = $" Data: {dataMilliseconds} ms;" +
                (enrichmentMilliseconds > 0 ? $" Enrichment: {enrichmentMilliseconds} ms;" : "") +
                $" geometry: {geometryMilliseconds} ms; metadata: {requestData.Timings.MetadataMilliseconds} ms; {totalFeatureCount} source features.";
            var topologyNote = $" Topology groups: {topology.Statistics.Groups}; operations: {topology.Statistics.UnionOperations + topology.Statistics.BufferOperations + topology.Statistics.DifferenceOperations + topology.Statistics.IntersectionOperations}; peak input: {topology.Statistics.PeakOperationInputCoordinates} points; topology: {topology.Statistics.TopologyMilliseconds:0} ms.";
            if (topology.Statistics.RoadBlocks > 0) topologyNote += $" Processed {topology.Statistics.RoadBlocks} enclosed road blocks separately.";
            if (topology.Statistics.RoadTiledGroups > 0) topologyNote += FormattableString.Invariant($" Used approximate bounded tiling for {topology.Statistics.RoadTiledGroups} road group(s); accepted tolerance: {OsmGeometryTolerance.MaximumVertexDeviationMapUnits:0.##} map units vertex deviation and {OsmGeometryTolerance.MaximumRelativeAreaResidual:E1} relative area residual.");
            if (topology.Statistics.UnionRetries > 0) topologyNote += $" Retried {topology.Statistics.UnionRetries} numerical union(s) with unary overlay.";
            if (topology.Statistics.ReusedLayers > 0) topologyNote += $" Reused {topology.Statistics.ReusedLayers} plan layer(s) at the current elevation.";
            if (IsCacheWarning(roadCacheDiagnostic)) topologyNote += $" Road plan cache: {roadCacheDiagnostic}.";
            if (IsCacheWarning(waterCacheDiagnostic)) topologyNote += $" Water plan cache: {waterCacheDiagnostic}.";
            var geometryNote = geometryFailures == 0 ? "" : $" Skipped {geometryFailures} OSM feature(s) during geometry conversion: {string.Join("; ", geometryNotes)}.";
            var hasDetails = geometryFailures > 0 || dataSet.UnavailableCategories.Count > 0 ||
                dataSet.CachedCategories.Count > 0 || !string.IsNullOrWhiteSpace(dataSet.StatusNote) ||
                topology.Statistics.RoadTiledGroups > 0 || topology.Statistics.UnionRetries > 0 ||
                IsCacheWarning(roadCacheDiagnostic) || IsCacheWarning(waterCacheDiagnostic);
            // Raw metrics accompany warnings and explicit recovery paths; the plain summary leads otherwise.
            var detailNote = hasDetails
                ? $" HTTP requests: {metrics.HttpRequestsStarted}; response data: {metrics.ResponseBytes / 1024.0:0.#} KiB; parse: {metrics.ParseMilliseconds} ms." + topologyNote
                : "";
            return new SolveResults
            {
                Buildings = buildingTree,
                Roads = roadTree,
                Water = waterTree,
                Green = greenTree,
                Rail = railTree,
                PlanCurves = planCurveTree,
                Attributes = attributeTree,
                Metadata = metadata,
                Status = totalFeatureCount == 0
                    ? "No OSM geometry was returned inside the current Spatial Context. " + dataSet.StatusNote + geometryNote
                    : $"{BuildStatusMessage(requestData, dataSet)} {sourceNote}.{timingNote}{detailNote}{geometryNote}",
                MessageLevel = geometryFailures > 0 ? GH_RuntimeMessageLevel.Warning : ResolveMessageLevel(totalFeatureCount, dataSet)
            };
        }

        private SolveResults ComputeSafe(RequestData requestData, CancellationToken token)
        {
            var computeTimer = System.Diagnostics.Stopwatch.StartNew();
            var version = Interlocked.Increment(ref _progressVersion);
            var active = 1;
            var progressSync = new object();
            var lastProgress = System.Diagnostics.Stopwatch.StartNew();
            string? lastText = null;
            void Progress(string text)
            {
                lock (progressSync)
                {
                    if (text == lastText || lastText is not null && lastProgress.ElapsedMilliseconds < 100) return;
                    lastText = text; lastProgress.Restart();
                }
                Eto.Forms.Application.Instance?.AsyncInvoke(() =>
                {
                    if (Volatile.Read(ref active) != 0 && Volatile.Read(ref _progressVersion) == version && !token.IsCancellationRequested && OnPingDocument() is not null)
                    { Message = text; OnDisplayExpired(false); }
                });
            }
            try
            {
                var result = Compute(requestData, token, Progress);
                requestData.Timings.ComputeMilliseconds = computeTimer.ElapsedMilliseconds;
                result.Timings = requestData.Timings;
                return result;
            }
            catch (Exception ex)
            {
                requestData.Timings.ComputeMilliseconds = computeTimer.ElapsedMilliseconds;
                return new SolveResults
                {
                    Status = ex.Message,
                    MessageLevel = GH_RuntimeMessageLevel.Error,
                    Timings = requestData.Timings
                };
            }
            finally
            {
                Volatile.Write(ref active, 0);
                Eto.Forms.Application.Instance?.AsyncInvoke(() =>
                {
                    if (Volatile.Read(ref _progressVersion) == version && OnPingDocument() is not null)
                    { Message = null; OnDisplayExpired(false); }
                });
            }
        }

        private static string BuildStatusMessage(RequestData requestData, OsmDataSet dataSet)
        {
            var summaryParts = new System.Collections.Generic.List<string>();

            if (requestData.IncludeBuildings)
            {
                summaryParts.Add(FormatCategoryCount(dataSet.Buildings.Count, "building"));
            }

            if (requestData.IncludeRoads)
            {
                summaryParts.Add(FormatCategoryCount(dataSet.Roads.Count, "road"));
            }

            if (requestData.IncludeWater)
            {
                summaryParts.Add(FormatCategoryCount(dataSet.WaterAreas.Count, "water area"));
            }

            if (requestData.IncludeGreen)
            {
                summaryParts.Add(FormatCategoryCount(dataSet.GreenAreas.Count, "green area"));
            }

            if (requestData.IncludeRail)
            {
                summaryParts.Add(FormatCategoryCount(dataSet.Rails.Count, "rail line"));
            }

            var summary = summaryParts.Count == 0
                ? "No OSM context groups were enabled."
                : $"Loaded OSM context: {string.Join(", ", summaryParts)}.";

            return string.IsNullOrWhiteSpace(dataSet.StatusNote)
                ? summary
                : $"{summary} {dataSet.StatusNote}";
        }

        private static GH_RuntimeMessageLevel? ResolveMessageLevel(int totalFeatureCount, OsmDataSet dataSet)
        {
            if (totalFeatureCount == 0 || dataSet.UnavailableCategories.Count > 0 || dataSet.CachedCategories.Count > 0)
            {
                return GH_RuntimeMessageLevel.Warning;
            }

            if (!string.IsNullOrWhiteSpace(dataSet.StatusNote) ||
                dataSet.UnavailableCategories.Count > 0 ||
                dataSet.CachedCategories.Count > 0)
            {
                return GH_RuntimeMessageLevel.Remark;
            }

            return null;
        }

        private void NormalizeInputConfiguration()
        {
            if (Params.Input.Count < 7)
            {
                return;
            }

            Params.Input[0].Optional = true;
            if (Params.Input.Count > 7) Params.Input[7].Optional = true;
            if (Params.Input.Count > 8) Params.Input[8].Optional = true;
        }

        private static bool TryGetLegacySpatialContext(string? text, out SpatialContext2D spatialContext)
        {
            spatialContext = null!;

            if (!RhinoSpatialInputParser.TryParseSpatialContext(text, out var parsedSpatialContext, out _) || parsedSpatialContext is null)
            {
                return false;
            }

            spatialContext = parsedSpatialContext;
            return true;
        }

        private static bool TryParseBooleanText(string? text, out bool value)
        {
            value = false;

            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            return bool.TryParse(text.Trim(), out value);
        }

        private static string FormatCategoryCount(int count, string singularLabel)
        {
            var pluralLabel = singularLabel.EndsWith("s", StringComparison.OrdinalIgnoreCase)
                ? singularLabel
                : $"{singularLabel}s";

            return count == 1
                ? $"1 {singularLabel}"
                : $"{count} {pluralLabel}";
        }

        private static string ResolveBaseUrl(string? baseUrl)
        {
            // Empty means the built-in tile source. Scheme-prefix validation (not
            // Uri.TryCreate) so {z}/{x}/{y} templates remain valid input.
            if (string.IsNullOrWhiteSpace(baseUrl)) return string.Empty;
            var trimmed = baseUrl.Trim();
            return trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                ? trimmed
                : string.Empty;
        }

        private static string HostOf(string url)
        {
            var schemeEnd = url.IndexOf("://", StringComparison.Ordinal);
            var rest = schemeEnd >= 0 ? url[(schemeEnd + 3)..] : url;
            var slash = rest.IndexOf('/');
            return slash >= 0 ? rest[..slash] : rest;
        }
    }
}
