using System;
using System.Reflection;
using Autodesk.Revit.DB;

namespace TR30Revit2027;

/// <summary>
/// Revit 2025 -> 2027 compatibility helpers called from rewritten TR30 IL.
/// </summary>
public static class RevitCompat
{
    private static readonly PropertyInfo s_xyzProp = typeof(IntersectionResult).GetProperty("XYZPoint") ?? throw new MissingMemberException("IntersectionResult.XYZPoint not found");
    private static readonly PropertyInfo s_paramProp = typeof(IntersectionResult).GetProperty("Parameter") ?? throw new MissingMemberException("IntersectionResult.Parameter not found");

    // Old Curve.Intersect(Curve) -> new Curve.Intersect(Curve, CurveIntersectResultOption.Simple).Result
    public static SetComparisonResult Intersect(Curve self, Curve other)
    {
        using var result = self.Intersect(other, CurveIntersectResultOption.Simple);
        return result.Result;
    }

    // Old Curve.Intersect(Curve, out IntersectionResultArray) -> Detailed result mapped to the old array shape.
    // IntersectionResult setters are non-public, so properties are populated via reflection.
    public static SetComparisonResult Intersect(Curve self, Curve other, out IntersectionResultArray resultArray)
    {
        using var result = self.Intersect(other, CurveIntersectResultOption.Detailed);
        var array = new IntersectionResultArray();
        var overlaps = result.GetOverlaps();
        if (overlaps != null)
        {
            foreach (var point in overlaps)
            {
                if (point == null) continue;
                var ir = new IntersectionResult();
                try { s_xyzProp.SetValue(ir, point.Point); } catch (Exception ex) { ShStatistics.LastError = ex.GetType().Name + ": " + ex.Message; }
                try { s_paramProp.SetValue(ir, point.FirstParameter); } catch { }
                array.Append(ir);
            }
        }
        resultArray = array;
        return result.Result;
    }

    // Old 3-arg string CreateEqualsRule(ElementId, string, bool) -> 2023+ 2-arg case-sensitive overload
    public static FilterRule CreateEqualsRule(ElementId parameter, string value)
    {
        return ParameterFilterRuleFactory.CreateEqualsRule(parameter, value);
    }

    public static class ShStatistics
    {
        public static string LastError = "";
    }
}
