using System;
using System.Collections.Generic;
using System.Linq;
using FireDetectionLayout.Core.Models;
using NetTopologySuite.Geometries;
using NetTopologySuite.Operation.Polygonize;
using NetTopologySuite.Operation.Union;

namespace FireDetectionLayout.Core.Geometry
{
    public sealed class WallPolygonizationResult
    {
        public List<Polygon2D> Compartments { get; } = new List<Polygon2D>();
        public List<Segment2D> DanglingEdges { get; } = new List<Segment2D>();

        /// <summary>Walls and downstands that reach the smoke-layer band and therefore bound smoke flow.</summary>
        public List<WallBarrier> ActiveWalls { get; } = new List<WallBarrier>();

        public int FilteredOutLowWalls { get; set; }
    }

    /// <summary>
    /// Stage 1: Builds closed physical smoke compartments from walls and ceiling-level
    /// downstands/bulkheads while ignoring low partitions and Revit room separators.
    /// </summary>
    public sealed class WallGraphPolygonizer
    {
        private static readonly GeometryFactory Factory = new GeometryFactory();

        public WallPolygonizationResult BuildCompartments(
            IReadOnlyList<WallBarrier> walls,
            double levelElevationMm,
            double referenceCeilingElevationMm,
            As1670_1Rules rules,
            IReadOnlyList<CeilingSurface>? ceilings = null)
        {
            var result = new WallPolygonizationResult();
            if (walls.Count == 0)
                return result;

            double ceilingHeight = Math.Max(1000.0, referenceCeilingElevationMm - levelElevationMm);
            double smokeBandDepth = Math.Max(rules.MinBulkheadBarrierDepthMm, ceilingHeight * rules.BulkheadBarrierHeightRatio);
            double smokeBandBottomZ = referenceCeilingElevationMm - smokeBandDepth;

            var activeSegments = new List<Segment2D>();
            CeilingCoverIndex? exposedDownstandIndex = null;
            foreach (var wall in walls)
            {
                if (wall.Centerline.Length < 10.0)
                    continue;

                // Wall or downstand must extend into the upper smoke-layer band to bound smoke flow.
                bool reachesSmokeBand = wall.TopElevationMm >= smokeBandBottomZ &&
                                        wall.BaseElevationMm <= referenceCeilingElevationMm + 200.0;
                if (reachesSmokeBand)
                {
                    activeSegments.Add(wall.Centerline);
                    result.ActiveWalls.Add(wall);
                    continue;
                }

                // A deep downstand above ceiling level (beam wrap, bulkhead) is hidden by a ceiling
                // but divides the smoke layer wherever the soffit is exposed.
                bool addedExposed = false;
                if (wall.BaseElevationMm > referenceCeilingElevationMm + 200.0)
                {
                    double soffitHeight = Math.Max(1000.0, wall.TopElevationMm - levelElevationMm);
                    double barrierDepth = Math.Max(rules.MinBulkheadBarrierDepthMm, soffitHeight * rules.BulkheadBarrierHeightRatio);
                    if (wall.TopElevationMm - wall.BaseElevationMm >= barrierDepth)
                    {
                        exposedDownstandIndex ??= new CeilingCoverIndex(ceilings);
                        foreach (var exposed in exposedDownstandIndex.ExposedParts(wall))
                        {
                            activeSegments.Add(exposed);
                            result.ActiveWalls.Add(new WallBarrier
                            {
                                ElementId = wall.ElementId,
                                SourceModel = wall.SourceModel,
                                TypeName = wall.TypeName,
                                Centerline = exposed,
                                ThicknessMm = wall.ThicknessMm,
                                BaseElevationMm = wall.BaseElevationMm,
                                TopElevationMm = wall.TopElevationMm,
                                IsStructuralBeamOrBulkhead = true,
                                IsCurtainWall = wall.IsCurtainWall,
                                IsRoomBounding = wall.IsRoomBounding
                            });
                            addedExposed = true;
                        }
                    }
                }

                if (!addedExposed)
                    result.FilteredOutLowWalls++;
            }

            if (activeSegments.Count < 3)
            {
                result.DanglingEdges.AddRange(activeSegments);
                return result;
            }

            var snapped = SnapEndpoints(activeSegments, rules.WallClosureToleranceMm);
            snapped = SnapTJunctions(snapped, result.ActiveWalls, rules.WallClosureToleranceMm);
            var lines = new List<NetTopologySuite.Geometries.Geometry>(snapped.Count);
            foreach (var seg in snapped)
            {
                if (seg.Length < 1.0) continue;
                lines.Add(Factory.CreateLineString(new[]
                {
                    new Coordinate(seg.Start.X, seg.Start.Y),
                    new Coordinate(seg.End.X, seg.End.Y)
                }));
            }

            if (lines.Count == 0)
                return result;

            // UnaryUnion nodes all intersecting wall segments cleanly before polygonization.
            var noded = UnaryUnionOp.Union(lines);
            var polygonizer = new Polygonizer();
            polygonizer.Add(noded);

            foreach (var poly in polygonizer.GetPolygons().OfType<Polygon>())
            {
                double areaSqM = poly.Area / 1_000_000.0;
                if (areaSqM < rules.MinCompartmentAreaSqM)
                    continue;

                result.Compartments.Add(ToPolygon2D(poly));
            }

            foreach (var dangle in polygonizer.GetDangles().OfType<LineString>())
            {
                if (dangle.NumPoints >= 2)
                {
                    var s = dangle.StartPoint;
                    var e = dangle.EndPoint;
                    result.DanglingEdges.Add(new Segment2D(new Point2D(s.X, s.Y), new Point2D(e.X, e.Y)));
                }
            }

            return result;
        }

        /// <summary>Finds the parts of a downstand that no ceiling passes beneath.</summary>
        private sealed class CeilingCoverIndex
        {
            private readonly List<(Polygon Footprint, double UndersideMm)> _ceilings =
                new List<(Polygon Footprint, double UndersideMm)>();

            public CeilingCoverIndex(IReadOnlyList<CeilingSurface>? ceilings)
            {
                if (ceilings == null)
                    return;

                foreach (var ceiling in ceilings)
                {
                    var footprint = TryToValidNtsPolygon(ceiling.Footprint);
                    if (footprint != null && ceiling.UndersideElevationMm.HasValue)
                        _ceilings.Add((footprint, ceiling.UndersideElevationMm.Value));
                }
            }

            private static NetTopologySuite.Geometries.Geometry? TryDifference(
                NetTopologySuite.Geometries.Geometry line, Polygon footprint)
            {
                try
                {
                    return NetTopologySuite.Operation.OverlayNG.OverlayNGRobust.Overlay(
                        line, footprint, NetTopologySuite.Operation.Overlay.SpatialFunction.Difference);
                }
                catch (TopologyException)
                {
                    return null;
                }
            }

            public IEnumerable<Segment2D> ExposedParts(WallBarrier wall)
            {
                NetTopologySuite.Geometries.Geometry line = Factory.CreateLineString(new[]
                {
                    new Coordinate(wall.Centerline.Start.X, wall.Centerline.Start.Y),
                    new Coordinate(wall.Centerline.End.X, wall.Centerline.End.Y)
                });

                foreach (var (footprint, undersideMm) in _ceilings)
                {
                    if (undersideMm > wall.BaseElevationMm + 50.0 ||
                        !footprint.EnvelopeInternal.Intersects(line.EnvelopeInternal))
                        continue;

                    // When the overlay fails, what is exposed is unknown: treat the downstand as hidden.
                    var remaining = TryDifference(line, footprint);
                    if (remaining == null || remaining.IsEmpty)
                        yield break;

                    line = remaining;
                }

                for (int i = 0; i < line.NumGeometries; i++)
                {
                    if (line.GetGeometryN(i) is LineString part && part.Length >= 300.0)
                    {
                        yield return new Segment2D(
                            new Point2D(part.StartPoint.X, part.StartPoint.Y),
                            new Point2D(part.EndPoint.X, part.EndPoint.Y));
                    }
                }
            }
        }

        private static List<Segment2D> SnapEndpoints(List<Segment2D> segments, double toleranceMm)
        {
            if (toleranceMm <= 0.0)
                return segments;

            var anchors = new List<Point2D>();
            Point2D Snap(Point2D pt)
            {
                for (int i = 0; i < anchors.Count; i++)
                {
                    if (anchors[i].DistanceTo(pt) <= toleranceMm)
                        return anchors[i];
                }
                var copy = new Point2D(pt.X, pt.Y);
                anchors.Add(copy);
                return copy;
            }

            var output = new List<Segment2D>(segments.Count);
            foreach (var seg in segments)
            {
                output.Add(new Segment2D(Snap(seg.Start), Snap(seg.End)));
            }
            return output;
        }

        /// <summary>
        /// Closes T-junctions where a wall's centreline stops at the finish face of a perpendicular
        /// wall (common across linked models and unjoined partitions). Only dangling endpoints are
        /// extended, and snap distance is capped so real openings/doorways are never bridged.
        /// </summary>
        private static List<Segment2D> SnapTJunctions(
            List<Segment2D> segments,
            IReadOnlyList<WallBarrier> activeWalls,
            double toleranceMm)
        {
            if (toleranceMm <= 0.0 || segments.Count < 2)
                return segments;

            double maxSnapCap = Math.Max(toleranceMm, 300.0);
            int n = segments.Count;
            var minX = new double[n];
            var maxX = new double[n];
            var minY = new double[n];
            var maxY = new double[n];
            for (int i = 0; i < n; i++)
            {
                var s = segments[i];
                minX[i] = Math.Min(s.Start.X, s.End.X);
                maxX[i] = Math.Max(s.Start.X, s.End.X);
                minY[i] = Math.Min(s.Start.Y, s.End.Y);
                maxY[i] = Math.Max(s.Start.Y, s.End.Y);
            }

            Point2D SnapFreeEnd(int i, Point2D p, Point2D otherEnd)
            {
                if (p.DistanceTo(otherEnd) < 1.0)
                    return p;

                // Already touching another wall segment -> not a dangling endpoint.
                for (int j = 0; j < n; j++)
                {
                    if (j == i) continue;
                    if (p.X < minX[j] - 1.5 || p.X > maxX[j] + 1.5 ||
                        p.Y < minY[j] - 1.5 || p.Y > maxY[j] + 1.5)
                        continue;

                    if (DistancePointToSegment(p, segments[j], out _) <= 1.0)
                        return p;
                }

                double myThickness = i < activeWalls.Count ? activeWalls[i].ThicknessMm : 0.0;
                Point2D? bestRay = null;
                double bestRayDist = double.MaxValue;
                Point2D? bestProj = null;
                double bestProjDist = double.MaxValue;

                for (int j = 0; j < n; j++)
                {
                    if (j == i) continue;
                    if (p.X < minX[j] - maxSnapCap || p.X > maxX[j] + maxSnapCap ||
                        p.Y < minY[j] - maxSnapCap || p.Y > maxY[j] + maxSnapCap)
                        continue;

                    double otherThickness = j < activeWalls.Count ? activeWalls[j].ThicknessMm : 0.0;
                    double wallAllowance = (myThickness + otherThickness) * 0.5 + 25.0;
                    double snapTol = Math.Min(Math.Max(toleranceMm, wallAllowance), maxSnapCap);

                    if (TryRayIntersectSegment(otherEnd, p, segments[j], snapTol, out var rayHit, out double rayDist) &&
                        rayDist < bestRayDist)
                    {
                        bestRayDist = rayDist;
                        bestRay = rayHit;
                    }

                    double projDist = DistancePointToSegment(p, segments[j], out var projHit);
                    if (projDist > 1e-3 && projDist <= snapTol && projDist < bestProjDist)
                    {
                        bestProjDist = projDist;
                        bestProj = projHit;
                    }
                }

                return bestRay ?? bestProj ?? p;
            }

            var output = new List<Segment2D>(n);
            for (int i = 0; i < n; i++)
            {
                var s = segments[i];
                var newStart = SnapFreeEnd(i, s.Start, s.End);
                var newEnd = SnapFreeEnd(i, s.End, s.Start);
                output.Add(new Segment2D(newStart, newEnd));
            }
            return output;
        }

        private static double DistancePointToSegment(Point2D p, Segment2D seg, out Point2D closest)
        {
            double dx = seg.End.X - seg.Start.X;
            double dy = seg.End.Y - seg.Start.Y;
            double lenSq = dx * dx + dy * dy;
            if (lenSq < 1e-9)
            {
                closest = seg.Start;
                return p.DistanceTo(seg.Start);
            }

            double t = ((p.X - seg.Start.X) * dx + (p.Y - seg.Start.Y) * dy) / lenSq;
            if (t < 0.0) t = 0.0;
            else if (t > 1.0) t = 1.0;

            closest = new Point2D(seg.Start.X + t * dx, seg.Start.Y + t * dy);
            return p.DistanceTo(closest);
        }

        private static bool TryRayIntersectSegment(
            Point2D origin,
            Point2D tip,
            Segment2D target,
            double maxExtendMm,
            out Point2D hit,
            out double distanceMm)
        {
            hit = new Point2D();
            distanceMm = 0.0;

            double rdx = tip.X - origin.X;
            double rdy = tip.Y - origin.Y;
            double rLen = Math.Sqrt(rdx * rdx + rdy * rdy);
            if (rLen < 1e-6)
                return false;

            double ux = rdx / rLen;
            double uy = rdy / rLen;

            double sdx = target.End.X - target.Start.X;
            double sdy = target.End.Y - target.Start.Y;
            double denom = ux * sdy - uy * sdx;
            if (Math.Abs(denom) < 1e-6)
                return false;

            double qpx = target.Start.X - tip.X;
            double qpy = target.Start.Y - tip.Y;
            double t = (qpx * sdy - qpy * sdx) / denom;
            double u = (qpx * uy - qpy * ux) / denom;

            if (t <= 1e-3 || t > maxExtendMm || u < -1e-6 || u > 1.0 + 1e-6)
                return false;

            hit = new Point2D(tip.X + t * ux, tip.Y + t * uy);
            distanceMm = t;
            return true;
        }

        public static Polygon ToNtsPolygon(Polygon2D poly)
        {
            var allRings = new List<IReadOnlyList<Point2D>>();
            if (poly.OuterRing.Count >= 3)
                allRings.Add(poly.OuterRing);
            foreach (var hole in poly.Holes)
            {
                if (hole.Count >= 3)
                    allRings.Add(hole);
            }

            if (allRings.Count == 0)
                return Factory.CreatePolygon();

            // Defensively ensure the largest-area ring is treated as the outer shell so
            // snapshots with misordered Revit CurveLoops still build valid polygons.
            int outerIdx = 0;
            double maxArea = ComputeAbsRingArea(allRings[0]);
            for (int i = 1; i < allRings.Count; i++)
            {
                double area = ComputeAbsRingArea(allRings[i]);
                if (area > maxArea)
                {
                    maxArea = area;
                    outerIdx = i;
                }
            }

            var shell = Factory.CreateLinearRing(EnsureClosedRing(allRings[outerIdx]));
            var shellPoly = Factory.CreatePolygon(shell);
            var holes = new List<LinearRing>();
            for (int i = 0; i < allRings.Count; i++)
            {
                if (i == outerIdx)
                    continue;

                var holeRing = Factory.CreateLinearRing(EnsureClosedRing(allRings[i]));
                var holePoly = Factory.CreatePolygon(holeRing);
                if (!shellPoly.IsValid || shellPoly.Covers(holePoly))
                    holes.Add(holeRing);
            }
            return Factory.CreatePolygon(shell, holes.ToArray());
        }

        private static double ComputeAbsRingArea(IReadOnlyList<Point2D> ring)
        {
            double sum = 0.0;
            for (int i = 0; i < ring.Count; i++)
            {
                var a = ring[i];
                var b = ring[(i + 1) % ring.Count];
                sum += a.X * b.Y - b.X * a.Y;
            }
            return Math.Abs(sum) * 0.5;
        }

        private static Coordinate[] EnsureClosedRing(IReadOnlyList<Point2D> pts)
        {
            var coords = new List<Coordinate>(pts.Count + 1);
            foreach (var p in pts)
                coords.Add(new Coordinate(p.X, p.Y));

            if (coords.Count > 0 && !coords[0].Equals2D(coords[coords.Count - 1]))
                coords.Add(new Coordinate(coords[0].X, coords[0].Y));

            return coords.ToArray();
        }

        public static Polygon? TryToValidNtsPolygon(Polygon2D? poly)
        {
            if (poly == null || poly.OuterRing.Count < 3)
                return null;

            var nts = ToNtsPolygon(poly);
            if (nts.IsEmpty)
                return null;

            if (nts.IsValid)
                return nts;

            try
            {
                var repaired = nts.Buffer(0);
                if (repaired is Polygon validPoly && !validPoly.IsEmpty && validPoly.IsValid)
                    return validPoly;
                if (repaired is MultiPolygon mp && mp.NumGeometries > 0)
                {
                    Polygon? largest = null;
                    for (int i = 0; i < mp.NumGeometries; i++)
                    {
                        if (mp.GetGeometryN(i) is Polygon p && !p.IsEmpty && p.IsValid &&
                            (largest == null || p.Area > largest.Area))
                        {
                            largest = p;
                        }
                    }
                    return largest;
                }
            }
            catch
            {
                // Fall through and return null for irredeemable geometry.
            }

            return null;
        }

        public static Polygon2D ToPolygon2D(Polygon poly)
        {
            var result = new Polygon2D();
            var exterior = poly.ExteriorRing.Coordinates;
            for (int i = 0; i < exterior.Length - 1; i++)
                result.OuterRing.Add(new Point2D(exterior[i].X, exterior[i].Y));

            foreach (var interior in poly.InteriorRings)
            {
                var hole = new List<Point2D>();
                var coords = interior.Coordinates;
                for (int i = 0; i < coords.Length - 1; i++)
                    hole.Add(new Point2D(coords[i].X, coords[i].Y));
                if (hole.Count >= 3)
                    result.Holes.Add(hole);
            }

            return result;
        }
    }
}
