using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using GH_IO.Serialization;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rhino;
using Rhino.Display;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rhino.Render;
using RhinoSpatial.Core;

namespace RhinoSpatial
{
    public class LoadGeoTiffComponent : GH_TaskCapableComponent<LoadGeoTiffComponent.SolveResults>
    {
        private const long LargeRasterFileSizeBytes = 200L * 1024L * 1024L;
        private const long LargeRasterPixelCount = 40_000_000L;

        private Mesh? _previewMesh;
        private DisplayMaterial? _previewMaterial;
        private string? _previewImageFilePath;
        private BoundingBox _previewBox = BoundingBox.Empty;
        private GH_Material? _outputMaterial;
        private string? _outputMaterialFilePath;
        private string? _cachedRequestSignature;
        private SolveResults? _cachedResult;

        public class SolveResults
        {
            public string ImageFilePath { get; init; } = string.Empty;
            public Mesh? ImageMesh { get; init; }
            public string Status { get; init; } = string.Empty;
            public GH_RuntimeMessageLevel? MessageLevel { get; init; }
        }

        private sealed class RequestData
        {
            public string FilePath { get; init; } = string.Empty;
            public SpatialContext2D SpatialContext { get; init; } = null!;
            public string RequestSignature { get; init; } = string.Empty;
            public System.Threading.CancellationToken CancellationToken { get; init; }
        }

        public LoadGeoTiffComponent()
            : base("Load GeoTIFF", "Load GeoTIFF",
                "Load local georeferenced imagery or a remote COG window and align it to the shared RhinoSpatial spatial context.",
                "RhinoSpatial", "Sources")
        {
        }

        public override GH_Exposure Exposure => GH_Exposure.tertiary;

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
            pManager.AddTextParameter("GeoTIFF File", "GeoTIFF", "Local GeoTIFF/world-file image path or HTTP(S) COG TIFF URL.", GH_ParamAccess.item);
            pManager.AddTextParameter("Spatial Context", "Spatial Context", "Shared RhinoSpatial spatial context from the Spatial Context component.", GH_ParamAccess.item);
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddMeshParameter("Image Mesh", "Image Mesh", "Aligned local mesh for the GeoTIFF image.", GH_ParamAccess.item);
            pManager.AddGenericParameter("Material", "Material", "Material with the GeoTIFF already attached.", GH_ParamAccess.item);
            pManager.AddTextParameter("Image File", "Image File", "Local source image or selected remote COG PNG window used by the material.", GH_ParamAccess.item);
            pManager.AddTextParameter("Status", "Status", "Status or warning information from the GeoTIFF loader.", GH_ParamAccess.item);
        }

        protected override System.Drawing.Bitmap? Icon => IconLoader.Load("RhinoSpatial.Resources.LoadGeoTIFF.png");

        public override bool Read(GH_IReader reader)
        {
            var result = base.Read(reader);
            ClearPreviewState();
            return result;
        }

        protected override void SolveInstance(IGH_DataAccess dataAccess)
        {
            try
            {
                if (!TryGetRequestData(dataAccess, out var requestData))
                {
                    ClearPreviewState();
                    return;
                }

                if (TryGetCachedSolveResult(requestData, out var cachedResult))
                {
                    Message = string.Empty;
                    ApplySolveResults(dataAccess, cachedResult, requestData.SpatialContext);
                    return;
                }

                if (InPreSolve)
                {
                    Task<SolveResults> task = Task.Run(() => ComputeSafe(requestData), CancelToken);
                    TaskList.Add(task);
                    return;
                }

                if (!GetSolveResults(dataAccess, out SolveResults result))
                {
                    result = ComputeSafe(requestData);
                }

                if (CancelToken.IsCancellationRequested)
                {
                    Message = "Cancelled";
                    return;
                }

                // Failed solves are never cached: a transient read error must
                // be retried on the next solve with the unchanged input.
                if (result.MessageLevel == GH_RuntimeMessageLevel.Error)
                {
                    _cachedRequestSignature = null;
                    _cachedResult = null;
                }
                else
                {
                    CacheSolveResult(requestData, result);
                }
                Message = string.Empty;
                ApplySolveResults(dataAccess, result, requestData.SpatialContext);
            }
            catch (Exception ex)
            {
                if (CancelToken.IsCancellationRequested || ex is OperationCanceledException)
                {
                    Message = "Cancelled";
                    return;
                }
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, ex.Message);
            }
        }

        private bool TryGetRequestData(IGH_DataAccess dataAccess, out RequestData requestData)
        {
            requestData = new RequestData();

            string? filePath = null;
            string? spatialContextText = null;

            dataAccess.GetData(0, ref filePath);
            dataAccess.GetData(1, ref spatialContextText);

            if (string.IsNullOrWhiteSpace(filePath))
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "GeoTIFF File is required.");
                return false;
            }

            if (!File.Exists(filePath.Trim()) && !CogReader.LooksLike(filePath.Trim()))
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, $"GeoTIFF file not found: {filePath}");
                return false;
            }

            if (!RhinoSpatialInputParser.TryGetRequiredSpatialContext(spatialContextText, out var spatialContext, out var errorMessage))
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, errorMessage);
                return false;
            }

            requestData = new RequestData
            {
                FilePath = filePath.Trim(),
                SpatialContext = spatialContext,
                RequestSignature = BuildRequestSignature(filePath.Trim(), spatialContext),
                CancellationToken = CancelToken
            };

            return true;
        }

        private SolveResults Compute(RequestData requestData)
        {
            var remote=CogReader.LooksLike(requestData.FilePath)
                ?new CogReader().ReadImageAsync(requestData.FilePath,requestData.SpatialContext,requestData.CancellationToken).GetAwaiter().GetResult():null;
            var rasterInfo = remote?.Image??GeoTiffInfoCache.GetOrRead(requestData.FilePath);

            if (!TryCreateImageMesh(
                    rasterInfo,
                    requestData.SpatialContext,
                    out var imageMesh,
                    out var transformedBoundingBox,
                    out var clippedToSpatialContext,
                    out var overlapRatio))
            {
                return new SolveResults
                {
                    Status = NoOverlapStatus(rasterInfo),
                    MessageLevel = GH_RuntimeMessageLevel.Warning
                };
            }

            if (!RhinoSpatialContextTools.DoBoundingBoxesIntersect(
                    transformedBoundingBox,
                    RhinoSpatialContextTools.CreatePlacedBoundingBox(
                        requestData.SpatialContext.PlacementBoundingBox,
                        requestData.SpatialContext.PlacementOrigin,
                        requestData.SpatialContext.UseAbsoluteCoordinates)))
            {
                return new SolveResults
                {
                    ImageFilePath = rasterInfo.LocalFilePath,
                    Status = NoOverlapStatus(rasterInfo),
                    MessageLevel = GH_RuntimeMessageLevel.Warning
                };
            }

            if(remote is not null)return new SolveResults
            {
                ImageFilePath=rasterInfo.LocalFilePath,ImageMesh=imageMesh,
                Status=$"Loaded remote COG window {rasterInfo.Width}×{rasterInfo.Height} ({rasterInfo.SrsName}) from {remote.OverviewWidth}-pixel overview, {remote.RangeRequests} range request(s), {FormatFileSize(remote.TransferredBytes)} transferred. Aligned to the shared Spatial Context.",
                MessageLevel=GH_RuntimeMessageLevel.Remark
            };
            var largeRasterNote = BuildLargeRasterNote(rasterInfo);
            if (clippedToSpatialContext)
            {
                return new SolveResults
                {
                    ImageFilePath = rasterInfo.LocalFilePath,
                    ImageMesh = imageMesh,
                    Status = $"Loaded GeoTIFF '{Path.GetFileName(rasterInfo.LocalFilePath)}' ({rasterInfo.Width}×{rasterInfo.Height}, {rasterInfo.SrsName}) and clipped the preview to the selected Spatial Context. Visible overlap: {overlapRatio:P0}. The source file remains unchanged.{largeRasterNote}",
                    MessageLevel = GH_RuntimeMessageLevel.Remark
                };
            }

            return new SolveResults
            {
                ImageFilePath = rasterInfo.LocalFilePath,
                ImageMesh = imageMesh,
                Status = $"Loaded GeoTIFF '{Path.GetFileName(rasterInfo.LocalFilePath)}' ({rasterInfo.Width}×{rasterInfo.Height}, {rasterInfo.SrsName}) and aligned it to the current Spatial Context.{largeRasterNote}",
                MessageLevel = string.IsNullOrWhiteSpace(largeRasterNote) ? null : GH_RuntimeMessageLevel.Remark
            };
        }

        private SolveResults ComputeSafe(RequestData requestData)
        {
            try
            {
                return Compute(requestData);
            }
            catch (OperationCanceledException) when (requestData.CancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new SolveResults
                {
                    Status = $"Could not load '{Path.GetFileName(requestData.FilePath)}': {ex.Message}",
                    MessageLevel = GH_RuntimeMessageLevel.Error
                };
            }
        }

        // One honest no-overlap wording for both detection stages: name the
        // raster, say what is missing and what the user can do next.
        private static string NoOverlapStatus(GeoReferencedRasterInfo rasterInfo) =>
            $"No overlap: GeoTIFF '{Path.GetFileName(rasterInfo.LocalFilePath)}' ({rasterInfo.Width}×{rasterInfo.Height}, {rasterInfo.SrsName}) does not intersect the selected Spatial Context area. Move the study area onto the raster footprint or choose a covering source.";

        private bool TryGetCachedSolveResult(RequestData requestData, out SolveResults result)
        {
            result = default!;

            if (string.IsNullOrWhiteSpace(requestData.RequestSignature) ||
                string.IsNullOrWhiteSpace(_cachedRequestSignature) ||
                _cachedResult is null ||
                !string.Equals(_cachedRequestSignature, requestData.RequestSignature, StringComparison.Ordinal))
            {
                return false;
            }

            result = _cachedResult;
            return true;
        }

        private void CacheSolveResult(RequestData requestData, SolveResults result)
        {
            _cachedRequestSignature = requestData.RequestSignature;
            _cachedResult = result;
        }

        private void ApplySolveResults(IGH_DataAccess dataAccess, SolveResults result, SpatialContext2D spatialContext)
        {
            if (!string.IsNullOrWhiteSpace(result.Status) && result.MessageLevel.HasValue)
            {
                AddRuntimeMessage(result.MessageLevel.Value, result.Status);
            }

            var imageMesh = RhinoSpatialModelUnits.Geometry(result.ImageMesh, RhinoSpatialModelUnits.OutputScale(spatialContext));
            UpdatePreviewState(result, imageMesh);

            if (result.ImageMesh is not null)
            {
                dataAccess.SetData(0, imageMesh);

                var material = GetOrCreateOutputMaterial(result.ImageFilePath);
                if (material is not null)
                {
                    dataAccess.SetData(1, material);
                }

                if (!string.IsNullOrWhiteSpace(result.ImageFilePath))
                {
                    dataAccess.SetData(2, result.ImageFilePath);
                }
            }
            else if (result.MessageLevel != GH_RuntimeMessageLevel.Error)
            {
                // A completed solve without an image (for example no overlap
                // with the selected area) must not keep exposing the previous
                // solve's mesh, material and image file: Grasshopper retains
                // output data a solve does not set, and the output params also
                // preview that stale data. Failed and cancelled solves keep
                // their previous outputs deliberately.
                Params.Output[0].ClearData();
                Params.Output[1].ClearData();
                Params.Output[2].ClearData();
            }

            dataAccess.SetData(3, result.Status);
        }

        internal static bool TryCreateImageMesh(
            GeoReferencedRasterInfo rasterInfo, SpatialContext2D spatialContext,
            out Mesh imageMesh, out BoundingBox2D transformedBoundingBox,
            out bool clippedToSpatialContext, out double overlapRatio)
        {
            var data=RasterImageMeshBuilder.Build(rasterInfo,spatialContext);
            imageMesh=new Mesh();
            foreach(var p in data.Vertices) {imageMesh.Vertices.Add(p.X,p.Y,0);imageMesh.TextureCoordinates.Add((float)p.U,(float)p.V);}
            foreach(var f in data.Faces) imageMesh.Faces.AddFace(f.A,f.B,f.C);
            imageMesh.Normals.ComputeNormals();imageMesh.Compact();
            transformedBoundingBox=data.Vertices.Count==0 ? new BoundingBox2D(0,0,0,0) :
                new BoundingBox2D(data.Vertices.Min(p=>p.X),data.Vertices.Min(p=>p.Y),data.Vertices.Max(p=>p.X),data.Vertices.Max(p=>p.Y));
            clippedToSpatialContext=data.CoverageRatio<0.999; overlapRatio=data.CoverageRatio;
            return data.Faces.Count>0;
        }

        private static string BuildLargeRasterNote(GeoReferencedRasterInfo rasterInfo)
        {
            var pixelCount = (long)rasterInfo.Width * rasterInfo.Height;
            if (pixelCount <= LargeRasterPixelCount && rasterInfo.FileSizeBytes <= LargeRasterFileSizeBytes)
            {
                return string.Empty;
            }

            return $" Large rasters can take longer to preview and bake ({FormatFileSize(rasterInfo.FileSizeBytes)}).";
        }

        private static string FormatFileSize(long bytes)
        {
            const double kilobyte = 1024.0;
            const double megabyte = kilobyte * 1024.0;
            const double gigabyte = megabyte * 1024.0;

            if (bytes >= gigabyte)
            {
                return $"{bytes / gigabyte:0.0} GB";
            }

            if (bytes >= megabyte)
            {
                return $"{bytes / megabyte:0.0} MB";
            }

            if (bytes >= kilobyte)
            {
                return $"{bytes / kilobyte:0.0} KB";
            }

            return $"{bytes} B";
        }

        private void UpdatePreviewState(SolveResults result, Mesh? imageMesh)
        {
            if (result.ImageMesh is null || string.IsNullOrWhiteSpace(result.ImageFilePath))
            {
                ClearPreviewState();
                return;
            }

            _previewMesh = imageMesh;
            if (_previewMaterial is null || !string.Equals(_previewImageFilePath, result.ImageFilePath, StringComparison.OrdinalIgnoreCase))
            {
                _previewMaterial = RhinoSpatialRasterDisplayTools.CreateDisplayMaterial(result.ImageFilePath);
            }

            _previewImageFilePath = result.ImageFilePath;
            _previewBox = _previewMesh?.GetBoundingBox(false) ?? BoundingBox.Empty;
        }

        private void ClearPreviewState()
        {
            _previewMesh = null;
            _previewMaterial = null;
            _previewImageFilePath = null;
            _previewBox = BoundingBox.Empty;
            _cachedRequestSignature = null;
            _cachedResult = null;
        }

        private GH_Material? GetOrCreateOutputMaterial(string imageFilePath)
        {
            if (string.IsNullOrWhiteSpace(imageFilePath))
            {
                _outputMaterial = null;
                _outputMaterialFilePath = null;
                return null;
            }

            if (_outputMaterial is not null &&
                string.Equals(_outputMaterialFilePath, imageFilePath, StringComparison.OrdinalIgnoreCase))
            {
                return _outputMaterial;
            }

            _outputMaterial = RhinoSpatialRasterDisplayTools.CreateGrasshopperMaterial(imageFilePath);
            _outputMaterialFilePath = imageFilePath;
            return _outputMaterial;
        }

        public override BoundingBox ClippingBox => _previewBox.IsValid ? _previewBox : BoundingBox.Empty;

        public override void DrawViewportMeshes(IGH_PreviewArgs args)
        {
            base.DrawViewportMeshes(args);

            if (_previewMesh is null || _previewMaterial is null)
            {
                return;
            }

            args.Display.DrawMeshShaded(_previewMesh, _previewMaterial);
        }

        public override void BakeGeometry(RhinoDoc doc, List<Guid> objIds)
        {
            BakeGeometry(doc, new ObjectAttributes(), objIds);
        }

        public override void BakeGeometry(RhinoDoc doc, ObjectAttributes att, List<Guid> objIds)
        {
            if (_previewMesh is null || string.IsNullOrWhiteSpace(_previewImageFilePath) || !File.Exists(_previewImageFilePath))
            {
                return;
            }

            var objectId = RhinoSpatialRasterDisplayTools.BakeTexturedMesh(doc, _previewMesh, _previewImageFilePath, att);
            if (objectId != Guid.Empty)
            {
                objIds.Add(objectId);
            }
        }

        private static string BuildRequestSignature(string filePath, SpatialContext2D spatialContext)
        {
            if(CogReader.LooksLike(filePath))return string.Empty; // Revalidate the remote representation on a new solve.
            var fileInfo = new FileInfo(filePath);

            return string.Create(
                CultureInfo.InvariantCulture,
                $"{fileInfo.FullName}|{fileInfo.Length}|{fileInfo.LastWriteTimeUtc.Ticks}|{RasterSidecars.Signature(filePath)}|" +
                $"{spatialContext.ResolvedSrs}|{spatialContext.UseAbsoluteCoordinates}|" +
                $"{FormatBoundingBox(spatialContext.PlacementBoundingBox)}|" +
                $"{FormatCoordinate(spatialContext.PlacementOrigin)}");
        }

        private static string FormatBoundingBox(BoundingBox2D boundingBox)
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"{boundingBox.MinX:F6},{boundingBox.MinY:F6},{boundingBox.MaxX:F6},{boundingBox.MaxY:F6}");
        }

        private static string FormatCoordinate(Coordinate2D coordinate)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{coordinate.X:F6},{coordinate.Y:F6}");
        }

        public override Guid ComponentGuid => new Guid("5cf2c75a-1f04-458d-bb6f-f8ab7af59bfb");
    }
}
