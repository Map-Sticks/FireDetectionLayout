using System;
using System.Collections.Generic;
using System.Linq;
using FireDetectionLayout.Core.Models;
using NetTopologySuite.Geometries;
using NetTopologySuite.Operation.Overlay;
using NetTopologySuite.Operation.OverlayNG;
using NetTopologySuite.Operation.Valid;

namespace FireDetectionLayout.Core.Geometry
{
    public sealed class CompartmentCeilingAnalysis
    {
        public CeilingKind Kind { get; set; } = CeilingKind.ExposedOrNone;
        public double DominantElevationMm { get; set; }
        public CeilingSurface? PrimaryTileCeiling { get; set; }
        public CeilingSurface? PrimaryCeiling { get; set; }
        public CeilingSurface? PrimarySoffit { get; set; }
        public double CoverageRatio { get; set; }
        public double TileShareRatio { get; set; }
        public double PlasterboardShareRatio { get; set; }

        public bool HasInvalidRoomBoundary { get; set; }

        /// <summary>Every ceiling that overlaps the compartment, largest overlap first.</summary>
        public List<CeilingOverlap> OverlappingCeilings { get; } = new List<CeilingOverlap>();

        public List<string> Notes { get; } = new List<string>();
    }

    public sealed class CeilingOverlap
    {
        public CeilingOverlap(CeilingSurface ceiling, CeilingKind kind, double overlapAreaSqMm)
        {
            Ceiling = ceiling;
            Kind = kind;
            OverlapAreaSqMm = overlapAreaSqMm;
        }

        public CeilingSurface Ceiling { get; }
        public CeilingKind Kind { get; }
        public double OverlapAreaSqMm { get; }

        public bool HasTileGrid =>
            Kind == CeilingKind.SuspendedTile && CeilingClassifier.IsSupportedTileGrid(Ceiling.TileGrid);
    }

    /// <summary>
    /// Classifies individual Revit ceilings and the combined ceiling finish inside
    /// a physical wall-bounded smoke compartment.
    /// </summary>
    public sealed class CeilingClassifier
    {
        public static bool IsSupportedTileGrid(TileGridSpec? grid) =>
            grid != null && IsSupportedTileModule(grid.PitchUMm, grid.PitchVMm);

        public static bool IsSupportedTileModule(double pitchU, double pitchV)
        {
            double shortSide = Math.Min(pitchU, pitchV), longSide = Math.Max(pitchU, pitchV);
            bool near(double a, double b) => Math.Abs(a - b) <= 5.0;
            return (near(shortSide, 300) && (near(longSide, 300) || near(longSide, 1200))) ||
                   (near(shortSide, 600) && (near(longSide, 600) || near(longSide, 1200)));
        }

        public static bool IsTileFillPattern(int gridCount, double angleU, double angleV,
            double pitchU, double pitchV, bool hasDashes) =>
            gridCount == 2 && !hasDashes && Math.Abs(Math.Cos(angleU - angleV)) <= 0.01 &&
            IsSupportedTileModule(pitchU, pitchV);

        public CeilingKind ClassifySurface(CeilingSurface ceiling, CeilingClassificationRules rules)
        {
            if (Math.Abs(ceiling.SlopeDegrees) >= rules.SlopedCeilingThresholdDegrees)
                return CeilingKind.Sloped;

            foreach (var name in new[] { ceiling.TypeName, ceiling.MaterialName })
            {
                if (string.IsNullOrWhiteSpace(name)) continue;
                bool matches(string k) => !string.IsNullOrWhiteSpace(k) && name.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0;
                // Older profiles included "set" (also matches "setout") and "suspended" (also applies to flush).
                if (rules.PlasterboardKeywords.Any(k => !string.Equals(k, "set", StringComparison.OrdinalIgnoreCase) && matches(k)))
                    return CeilingKind.Plasterboard;
                if (!matches("setout") && !matches("set-out") && !matches("coordination") &&
                    rules.TileKeywords.Any(k => !string.Equals(k, "suspended", StringComparison.OrdinalIgnoreCase) && matches(k)))
                    return CeilingKind.SuspendedTile;
            }

            // A material hatch alone, especially an old inferred set-out, is not finish evidence.
            return IsSupportedTileGrid(ceiling.TileGrid) &&
                   (ceiling.TileGrid!.Source == "RevitGetCeilingGridLines" || ceiling.TileGrid.Source == "UserPicked")
                ? CeilingKind.SuspendedTile : CeilingKind.Unknown;
        }

        public CompartmentCeilingAnalysis AnalyzeCompartment(
            Polygon2D compartmentPolygon,
            IReadOnlyList<CeilingSurface> ceilings,
            double fallbackElevationMm,
            CeilingClassificationRules rules,
            IReadOnlyList<CeilingSurface>? soffits = null)
        {
            var analysis = new CompartmentCeilingAnalysis
            {
                DominantElevationMm = fallbackElevationMm
            };

            var compNts = ValidatedFootprint(compartmentPolygon, out var boundaryError);
            if (compNts == null)
            {
                analysis.Kind = CeilingKind.Unknown;
                analysis.HasInvalidRoomBoundary = true;
                analysis.Notes.Add($"Invalid compartment boundary: {boundaryError}. Layout withheld.");
                return analysis;
            }

            double compArea = compNts.Area;
            if (compArea <= 1.0)
                return analysis;

            var compBounds = compartmentPolygon.GetBounds();
            if (ceilings.Count == 0)
            {
                analysis.Kind = CeilingKind.ExposedOrNone;
                ResolveExposedSoffit(compNts, compBounds, soffits, fallbackElevationMm, analysis, rules);
                return analysis;
            }

            double tileArea = 0, plasterArea = 0, slopedArea = 0, unknownArea = 0;
            double bestTileArea = 0, bestAnyArea = 0;
            string? unrecognisedType = null;
            bool unreadableCeiling = false;

            foreach (var ceiling in ceilings)
            {
                if (!compBounds.Intersects(ceiling.Footprint.GetBounds(), 10.0))
                    continue;

                string ceilingLabel = $"ceiling '{ceiling.SourceModel}:{ceiling.ElementId}'";
                var ceilNts = ValidatedFootprint(ceiling.Footprint, out var ceilingError);
                if (ceilNts == null)
                {
                    unreadableCeiling = true;
                    analysis.Notes.Add($"Invalid {ceilingLabel}: {ceilingError}. Its footprint was not used.");
                    continue;
                }

                double overlap;
                try
                {
                    // Legacy overlay can fail on near-coincident edges after Revit unit/link transforms.
                    overlap = OverlayNGRobust.Overlay(compNts, ceilNts, SpatialFunction.Intersection).Area;
                }
                catch (TopologyException error)
                {
                    unreadableCeiling = true;
                    analysis.Notes.Add($"Overlap failed for {ceilingLabel}: {error.Message}. Its footprint was not used.");
                    continue;
                }

                if (overlap < 10_000.0) // < 0.01 m^2
                    continue;

                var kind = ClassifySurface(ceiling, rules);
                analysis.OverlappingCeilings.Add(new CeilingOverlap(ceiling, kind, overlap));
                if (kind == CeilingKind.Unknown && unrecognisedType == null)
                    unrecognisedType = ceiling.TypeName;

                switch (kind)
                {
                    case CeilingKind.SuspendedTile:
                        tileArea += overlap;
                        if (overlap > bestTileArea)
                        {
                            bestTileArea = overlap;
                            analysis.PrimaryTileCeiling = ceiling;
                        }
                        break;
                    case CeilingKind.Plasterboard:
                        plasterArea += overlap;
                        break;
                    case CeilingKind.Sloped:
                        slopedArea += overlap;
                        break;
                    default:
                        unknownArea += overlap;
                        break;
                }

                if (overlap > bestAnyArea)
                {
                    bestAnyArea = overlap;
                    analysis.PrimaryCeiling = ceiling;
                    analysis.DominantElevationMm = ceiling.UndersideElevationMm ?? fallbackElevationMm;
                }
            }

            analysis.OverlappingCeilings.Sort((a, b) => b.OverlapAreaSqMm.CompareTo(a.OverlapAreaSqMm));

            // Ceilings whose type is not recognised are laid out as flush (plasterboard-like) ceilings.
            double flushArea = plasterArea + unknownArea;
            double totalCovered = tileArea + flushArea + slopedArea;
            analysis.CoverageRatio = Math.Min(1.0, totalCovered / compArea);
            analysis.TileShareRatio = tileArea / compArea;
            analysis.PlasterboardShareRatio = plasterArea / compArea;

            if (slopedArea > 0)
            {
                analysis.Kind = CeilingKind.Sloped;
                analysis.Notes.Add("Sloped ceiling detected; automatic placement withheld.");
            }
            else if (analysis.CoverageRatio < 0.25)
            {
                analysis.Kind = unreadableCeiling ? CeilingKind.Unknown : CeilingKind.ExposedOrNone;
                analysis.PrimaryCeiling = null;
                analysis.PrimaryTileCeiling = null;
                ResolveExposedSoffit(compNts, compBounds, soffits, fallbackElevationMm, analysis, rules);
            }
            else if (analysis.TileShareRatio >= rules.MinMixedFinishShareRatio &&
                     analysis.PlasterboardShareRatio >= rules.MinMixedFinishShareRatio)
            {
                analysis.Kind = CeilingKind.MixedFinish;
                analysis.Notes.Add("Mixed finish (tiled field + plasterboard margin): assess full wall compartment, prefer tiles.");
            }
            else if (tileArea >= flushArea && tileArea > 0)
            {
                analysis.Kind = CeilingKind.SuspendedTile;
            }
            else
            {
                analysis.Kind = plasterArea > unknownArea ? CeilingKind.Plasterboard : CeilingKind.Unknown;
            }

            if (unreadableCeiling && analysis.Kind != CeilingKind.Sloped)
            {
                analysis.Kind = CeilingKind.Unknown;
                analysis.PrimaryTileCeiling = null;
                analysis.Notes.Add("Unknown ceiling extent: using the basic room grid without tile snapping.");
            }
            if (unrecognisedType != null &&
                analysis.Kind != CeilingKind.ExposedOrNone && analysis.Kind != CeilingKind.Sloped)
            {
                analysis.Notes.Add(
                    $"Unrecognised ceiling '{unrecognisedType}': assuming flush layout; verify finish and mounting before approval.");
            }

            if (analysis.PrimaryCeiling != null && !analysis.PrimaryCeiling.UndersideElevationMm.HasValue &&
                analysis.Kind != CeilingKind.Sloped)
                ResolveExposedSoffit(compNts, compBounds, soffits, fallbackElevationMm, analysis, rules);

            return analysis;
        }

        private static void ResolveExposedSoffit(
            Polygon compNts,
            BoundingBox2D compBounds,
            IReadOnlyList<CeilingSurface>? soffits,
            double fallbackElevationMm,
            CompartmentCeilingAnalysis analysis,
            CeilingClassificationRules rules)
        {
            CeilingSurface? bestSoffit = null;
            double bestOverlap = 0.0;
            double lowestElevMm = double.PositiveInfinity;

            if (soffits != null)
            {
                foreach (var soffit in soffits)
                {
                    if (!soffit.UndersideElevationMm.HasValue || soffit.Footprint.OuterRing.Count < 3 ||
                        !compBounds.Intersects(soffit.Footprint.GetBounds(), 10.0))
                        continue;

                    Polygon soffitNts;
                    try
                    {
                        soffitNts = WallGraphPolygonizer.ToNtsPolygon(soffit.Footprint);
                        if (new IsValidOp(soffitNts).ValidationError != null)
                            continue;
                    }
                    catch (ArgumentException)
                    {
                        continue;
                    }

                    double overlap;
                    try
                    {
                        overlap = OverlayNGRobust.Overlay(compNts, soffitNts, SpatialFunction.Intersection).Area;
                    }
                    catch (TopologyException)
                    {
                        continue;
                    }

                    if (overlap < 10_000.0)
                        continue;

                    // Prefer the lowest overhead soffit (e.g. floor slab directly above); break ties by overlap area.
                    const double elevTieToleranceMm = 50.0;
                    double elevation = soffit.UndersideElevationMm.Value;
                    if (elevation < lowestElevMm - elevTieToleranceMm ||
                        (Math.Abs(elevation - lowestElevMm) <= elevTieToleranceMm && overlap > bestOverlap))
                    {
                        lowestElevMm = elevation;
                        bestOverlap = overlap;
                        bestSoffit = soffit;
                    }
                }
            }

            if (bestSoffit != null)
            {
                analysis.PrimarySoffit = bestSoffit;
                analysis.DominantElevationMm = lowestElevMm;
                if (Math.Abs(bestSoffit.SlopeDegrees) >= rules.SlopedCeilingThresholdDegrees)
                {
                    analysis.Kind = CeilingKind.Sloped;
                    analysis.Notes.Add("Sloped overhead soffit detected; automatic placement withheld.");
                    return;
                }
                string soffitLabel = string.IsNullOrWhiteSpace(bestSoffit.TypeName)
                    ? "overhead soffit"
                    : $"overhead soffit '{bestSoffit.TypeName}'";
                analysis.Notes.Add(analysis.PrimaryCeiling == null
                    ? $"No ceiling detected; assuming flush layout at {soffitLabel} ({lowestElevMm:F0} mm). Confirm exposed soffit mounting."
                    : $"Ceiling underside height unavailable; using {soffitLabel} ({lowestElevMm:F0} mm). Confirm mounting height.");
            }
            else
            {
                analysis.DominantElevationMm = fallbackElevationMm;
                analysis.Notes.Add(analysis.PrimaryCeiling == null
                    ? $"No ceiling or overhead soffit detected; assuming flush layout at fallback elevation ({fallbackElevationMm:F0} mm). Confirm height and mounting."
                    : $"Ceiling and soffit heights unavailable; assuming elevation {fallbackElevationMm:F0} mm. Confirm mounting height.");
            }
        }

        internal static Polygon? ValidatedFootprint(Polygon2D footprint, out string? reason)
        {
            if (footprint.OuterRing.Count < 3 || footprint.Holes.Any(hole => hole.Count < 3))
            {
                reason = "a boundary ring has fewer than three points";
                return null;
            }

            Polygon polygon;
            try
            {
                polygon = WallGraphPolygonizer.ToNtsPolygon(footprint);
            }
            catch (ArgumentException error)
            {
                reason = error.Message;
                return null;
            }

            var validationError = new IsValidOp(polygon).ValidationError;
            if (validationError != null)
            {
                reason = validationError.ToString();
                return null;
            }

            reason = null;
            return polygon;
        }

        public static bool HasReadableFootprint(CeilingSurface ceiling) =>
            ValidatedFootprint(ceiling.Footprint, out _) != null;
    }
}
