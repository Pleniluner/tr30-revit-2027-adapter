using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;

namespace TR30Verify2027;

/// <summary>
/// Optional diagnostic add-in for checking a TR30 2027 deployment inside Revit 2027:
/// shim behaviour, module/method JIT coverage, and creating a document from the TR30 template.
/// Configure with environment variables TR30_DIR, TR30_VERIFY_LOG, TR30_TEMPLATE and TR30_TEST_RVT.
/// </summary>
public class VerifyApp : IExternalApplication
{
    static readonly string TgDir = Environment.GetEnvironmentVariable("TR30_DIR") ?? @"C:\Program Files\Tangent\TR30Arch\2027";
    static readonly string LogPath = Environment.GetEnvironmentVariable("TR30_VERIFY_LOG") ?? Path.Combine(AppContext.BaseDirectory, "revit-verify.log");
    static UIApplication s_uiApp;
    static UIControlledApplication s_ctrlApp;
    static bool s_templateTested;
    static readonly object s_lock = new object();

    static void W(string s)
    {
        lock (s_lock)
        {
            string dir = Path.GetDirectoryName(LogPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.AppendAllText(LogPath, $"[{DateTime.Now:HH:mm:ss.fff}] {s}\r\n", new UTF8Encoding(false));
        }
    }

    public Result OnStartup(UIControlledApplication application)
    {
        W("VerifyApp.OnStartup begin; Revit=" + application.ControlledApplication.VersionNumber + " build=" + application.ControlledApplication.VersionBuild);
        try
        {
            var tu = Assembly.LoadFrom(Path.Combine(TgDir, "TgUtility.dll"));
            var rc = tu.GetType("TgUtility.RevitExtend.RevitCore", true);
            var mi = rc.GetMethod("GetUIApplication", BindingFlags.Public | BindingFlags.Static);
            var uiApp = mi.Invoke(null, new object[] { application });
            s_uiApp = (UIApplication)uiApp;
            W("TgUtility.RevitCore.GetUIApplication OK -> " + s_uiApp?.GetType().FullName + " version=" + s_uiApp?.Application?.VersionNumber);
        }
        catch (Exception ex) { W("TgUtility.GetUIApplication FAIL: " + ex); }

        try
        {
            var shimAsm = Assembly.LoadFrom(Path.Combine(TgDir, "TR30Revit2027.Shim.dll"));
            var compat = shimAsm.GetType("TR30Revit2027.RevitCompat", true);
            var line1 = Autodesk.Revit.DB.Line.CreateBound(new Autodesk.Revit.DB.XYZ(0, 0, 0), new Autodesk.Revit.DB.XYZ(10, 0, 0));
            var line2 = Autodesk.Revit.DB.Line.CreateBound(new Autodesk.Revit.DB.XYZ(5, -5, 0), new Autodesk.Revit.DB.XYZ(5, 5, 0));
            var m1 = compat.GetMethod("Intersect", new[] { typeof(Autodesk.Revit.DB.Curve), typeof(Autodesk.Revit.DB.Curve) });
            W("Shim.Intersect(2 args) -> " + m1.Invoke(null, new object[] { line1, line2 }));
            var m2 = compat.GetMethod("Intersect", new[] { typeof(Autodesk.Revit.DB.Curve), typeof(Autodesk.Revit.DB.Curve), typeof(Autodesk.Revit.DB.IntersectionResultArray).MakeByRefType() });
            object[] a2 = { line1, line2, null };
            var r2 = m2.Invoke(null, a2);
            var arr = (Autodesk.Revit.DB.IntersectionResultArray)a2[2];
            string pt = "null";
            try { if (arr != null && arr.Size > 0) { var ir = arr.get_Item(0); pt = (ir.XYZPoint == null ? "null" : ir.XYZPoint.ToString()) + " param=" + ir.Parameter; } }
            catch (Exception ex) { pt = "READERR " + ex.GetType().Name + ": " + ex.Message; }
            W("Shim.Intersect(detailed) -> " + r2 + " size=" + (arr?.Size ?? -1) + " item0=" + pt);
        }
        catch (Exception ex) { W("Shim.Intersect FAIL: " + ex); }

        try
        {
            var tgc = Assembly.LoadFrom(Path.Combine(TgDir, "TgGenericClass.dll"));
            var te = tgc.GetType("TgGenericClass.TgEncrypt", true);
            var init = te.GetMethod("InitEncrypt", BindingFlags.Public | BindingFlags.Static);
            W("TgEncrypt.InitEncrypt -> " + init?.Invoke(null, null));
        }
        catch (Exception ex) { W("TgEncrypt.InitEncrypt FAIL: " + ex); }

        try
        {
            int loaded = 0, jitOk = 0, jitFail = 0, depFail = 0, jitSkip = 0;
            var failCounts = new Dictionary<string, int>();
            var failSamples = new Dictionary<string, string>();
            void Fail(string key, string sample) { failCounts[key] = failCounts.TryGetValue(key, out var c) ? c + 1 : 1; if (!failSamples.ContainsKey(key)) failSamples[key] = sample; }
            foreach (var file in Directory.GetFiles(TgDir, "*.dll").OrderBy(x => x))
            {
                var fn = Path.GetFileName(file);
                if (!(fn.StartsWith("Tg") || fn.StartsWith("TangentExport") || fn.StartsWith("THvac"))) continue;
                Assembly asm;
                try { asm = Assembly.LoadFrom(file); } catch (Exception ex) { W("[LOADFAIL] " + fn + ": " + ex.Message); continue; }
                loaded++;
                Type[] types;
                try { types = asm.GetTypes(); } catch (ReflectionTypeLoadException rtle) { types = rtle.Types.Where(t => t != null).ToArray(); }
                foreach (var t in types)
                {
                    if (t == null || t.ContainsGenericParameters) continue;
                    MethodInfo[] methods;
                    try { methods = t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly); }
                    catch (Exception ex) { depFail++; Fail(ex.GetType().Name + ": " + ex.Message, fn + " :: " + t.FullName + " -> " + ex.Message); continue; }
                    foreach (var m in methods)
                    {
                        try
                        {
                            if (m.ContainsGenericParameters || m.IsAbstract || m.GetMethodBody() == null) { jitSkip++; continue; }
                            RuntimeHelpers.PrepareMethod(m.MethodHandle); jitOk++;
                        }
                        catch (FileNotFoundException ex) { depFail++; Fail("FileNotFound: " + ex.Message, fn + " :: " + t.FullName + "::" + m.Name + " -> " + ex.Message); }
                        catch (Exception ex) { jitFail++; Fail(ex.GetType().Name + ": " + ex.Message, fn + " :: " + t.FullName + "::" + m.Name + " -> " + ex.GetType().Name + ": " + ex.Message); }
                    }
                }
            }
            W($"modules loaded={loaded} jitOk={jitOk} jitFail={jitFail} depFail={depFail} jitSkip={jitSkip}");
            foreach (var kv in failCounts.OrderByDescending(k => k.Value)) W($"[FAIL x{kv.Value}] {kv.Key} || sample: {failSamples[kv.Key]}");
        }
        catch (Exception ex) { W("JIT scan FATAL: " + ex); }

        s_ctrlApp = application;
        application.Idling += OnIdling;
        W("VerifyApp.OnStartup done");
        return Result.Succeeded;
    }

    static void OnIdling(object sender, IdlingEventArgs e)
    {
        if (s_templateTested) return;
        s_templateTested = true;
        try { s_ctrlApp.Idling -= OnIdling; } catch { }
        try
        {
            string template = Environment.GetEnvironmentVariable("TR30_TEMPLATE") ?? Path.Combine(TgDir, "样板", "天正建筑样板.rte");
            if (!File.Exists(template))
            {
                W("TemplateTest skipped; template not found: " + template);
                return;
            }
            W("TemplateTest: NewProjectDocument(" + template + ")");
            var doc = s_uiApp.Application.NewProjectDocument(template);
            W("TemplateTest: created title=" + doc.Title + " isFamily=" + doc.IsFamilyDocument
                + " views=" + new Autodesk.Revit.DB.FilteredElementCollector(doc).OfClass(typeof(Autodesk.Revit.DB.View)).GetElementCount()
                + " levels=" + new Autodesk.Revit.DB.FilteredElementCollector(doc).OfClass(typeof(Autodesk.Revit.DB.Level)).GetElementCount());
            string tmp = Environment.GetEnvironmentVariable("TR30_TEST_RVT") ?? Path.Combine(Path.GetTempPath(), "tr30-2027-test.rvt");
            if (File.Exists(tmp)) File.Delete(tmp);
            doc.SaveAs(tmp);
            W("TemplateTest: saved " + tmp);
            doc.Close();
            s_uiApp.OpenAndActivateDocument(tmp);
            W("TemplateTest: OpenAndActivateDocument OK active=" + s_uiApp.ActiveUIDocument?.Document?.Title);
        }
        catch (Exception ex) { W("TemplateTest FAIL: " + ex); }
    }

    public Result OnShutdown(UIControlledApplication application) => Result.Succeeded;
}
