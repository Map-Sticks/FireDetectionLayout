using System;
using System.Collections.Generic;

namespace FireDetectionLayout.Core.Models
{
    /// <summary>
    /// Self-contained, Revit-independent snapshot of a floor or selected area.
    /// All linear coordinates and elevations are stored in millimetres (host model coordinates).
    /// </summary>
    public sealed class SceneSnapshot
    {
        public int SchemaVersion { get; set; } = 1;
        public SnapshotMetadata Metadata { get; set; } = new SnapshotMetadata();
        public List<WallBarrier> Walls { get; set; } = new List<WallBarrier>();
        public List<CeilingSurface> Ceilings { get; set; } = new List<CeilingSurface>();
        public List<CeilingSurface> Soffits { get; set; } = new List<CeilingSurface>();
        public List<RoomMetadata> Rooms { get; set; } = new List<RoomMetadata>();
        public List<RoomMetadata> Spaces { get; set; } = new List<RoomMetadata>();
        public List<MepObstacle> Obstacles { get; set; } = new List<MepObstacle>();
        public List<DoorFeature> Doors { get; set; } = new List<DoorFeature>();
        public List<ExistingFireDevice> ExistingDevices { get; set; } = new List<ExistingFireDevice>();
        public List<string> Diagnostics { get; set; } = new List<string>();

        /// <summary>
        /// Host Room / MEP Space element ids that limit the analysis to selected spaces.
        /// Empty means the whole level is analysed.
        /// </summary>
        public List<string> ScopeRoomElementIds { get; set; } = new List<string>();

        /// <summary>Optional image of the Revit view the snapshot was taken from, with its model extents.</summary>
        public ViewImageReference? ViewImage { get; set; }
    }

    /// <summary>
    /// A raster capture of the analysed Revit view, located in model coordinates so it can be
    /// drawn under the layout preview or handed to an external assessment.
    /// </summary>
    public sealed class ViewImageReference
    {
        public string FilePath { get; set; } = string.Empty;
        public double MinXMm { get; set; }
        public double MinYMm { get; set; }
        public double MaxXMm { get; set; }
        public double MaxYMm { get; set; }
    }

    public sealed class SnapshotMetadata
    {
        public string DocumentTitle { get; set; } = string.Empty;
        public string RevitVersion { get; set; } = string.Empty;
        public string ActiveViewName { get; set; } = string.Empty;
        public string LevelName { get; set; } = string.Empty;
        public string LevelElementId { get; set; } = string.Empty;
        public double LevelElevationMm { get; set; }
        public double DefaultCeilingHeightMm { get; set; } = 2700.0;
        public string PhaseName { get; set; } = string.Empty;
        public DateTime ExtractedUtc { get; set; } = DateTime.UtcNow;
        public List<string> IncludedLinks { get; set; } = new List<string>();
    }

    public sealed class WallBarrier
    {
        public string ElementId { get; set; } = string.Empty;
        public string SourceModel { get; set; } = "Host";
        public string TypeName { get; set; } = string.Empty;
        public Segment2D Centerline { get; set; } = new Segment2D();
        public double ThicknessMm { get; set; }
        public double BaseElevationMm { get; set; }
        public double TopElevationMm { get; set; }
        public bool IsStructuralBeamOrBulkhead { get; set; }
        public bool IsCurtainWall { get; set; }
        public bool IsRoomBounding { get; set; } = true;
    }

    public sealed class CeilingSurface
    {
        public string ElementId { get; set; } = string.Empty;
        public string SourceModel { get; set; } = "Host";
        public string TypeName { get; set; } = string.Empty;
        public string MaterialName { get; set; } = string.Empty;
        public double? UndersideElevationMm { get; set; }
        public double TopElevationMm { get; set; }
        public double SlopeDegrees { get; set; }
        public Polygon2D Footprint { get; set; } = new Polygon2D();
        public TileGridSpec? TileGrid { get; set; }
    }

    public sealed class RoomMetadata
    {
        public string ElementId { get; set; } = string.Empty;
        public string SourceModel { get; set; } = "Host";
        public string Number { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public bool IsSpace { get; set; }
        public bool IsEnclosed { get; set; } = true;
        public double AreaSqM { get; set; }
        public double UnboundedHeightMm { get; set; }
        public Point2D LocationPoint { get; set; } = new Point2D();
        public Polygon2D? Footprint { get; set; }
    }

    public enum MepObstacleCategory
    {
        LightingFixture,
        SupplyAirDiffuser,
        ReturnAirGrille,
        Sprinkler,
        AccessPanel,
        Other
    }

    public sealed class MepObstacle
    {
        public string ElementId { get; set; } = string.Empty;
        public string SourceModel { get; set; } = "Host";
        public MepObstacleCategory Category { get; set; }
        public string TypeName { get; set; } = string.Empty;
        public Point2D Center { get; set; } = new Point2D();
        public BoundingBox2D Bounds { get; set; } = new BoundingBox2D();
        public double ElevationMm { get; set; }
    }

    public sealed class DoorFeature
    {
        public string ElementId { get; set; } = string.Empty;
        public string SourceModel { get; set; } = "Host";
        public string TypeName { get; set; } = string.Empty;
        public Point2D Location { get; set; } = new Point2D();
        public bool IsFireOrSmokeDoor { get; set; }
    }

    public sealed class ExistingFireDevice
    {
        public string ElementId { get; set; } = string.Empty;
        public string FamilyName { get; set; } = string.Empty;
        public string TypeName { get; set; } = string.Empty;
        public DeviceRole? Role { get; set; }
        public Point2D Location { get; set; } = new Point2D();
        public double ElevationMm { get; set; }
        public double RotationDegrees { get; set; }
        public bool IsToolOwned { get; set; }

        /// <summary>Returns the explicit role if known, or infers it from family/type naming.</summary>
        public DeviceRole? ResolveRole() => Role ?? InferRole(FamilyName, TypeName);

        /// <summary>
        /// Infers whether an existing Revit fire/communication family is a ceiling detector or speaker.
        /// Non-detector fire alarm devices (MCPs, FIPs, strobes, isolators, etc.) return null.
        /// </summary>
        public static DeviceRole? InferRole(string? familyName, string? typeName)
        {
            string text = $"{familyName} {typeName}".ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(text))
                return null;

            // Exclude non-ceiling / non-detection fire alarm equipment.
            string[] ignored =
            {
                "manual", "call point", "mcp", "break glass", "panel", "fip", "mimic",
                "strobe", "beacon", "isolator", "module", "relay", "interface",
                "remote indicator", "duct", "beam", "aspirat", "flame", "gas"
            };
            foreach (string word in ignored)
            {
                if (text.Contains(word))
                    return null;
            }

            if (text.Contains("heat") || text.Contains("thermal"))
                return DeviceRole.HeatDetector;

            if (text.Contains("speaker") || text.Contains("ewis") || text.Contains("sounder") ||
                text.Contains("occupant warning") || text.Contains("ows") || text.Contains("horn"))
                return DeviceRole.EwisSpeaker;

            if (text.Contains("smoke") || text.Contains("photo") || text.Contains("optical") ||
                text.Contains("multi-sensor") || text.Contains("multisensor") || text.Contains("detector"))
                return DeviceRole.SmokeDetector;

            return null;
        }
    }
}
