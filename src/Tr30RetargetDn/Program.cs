using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using dnlib.DotNet.Writer;

// Tr30RetargetDn <srcDir> <dstDir> <revitApiDll> <shimDll> [revitVer] [adWindowsVer] [dryRun]
// Rewrites TR30 assemblies compiled against Revit 2025 / AdWindows 5.0.3.1 for Revit 2027:
//   * RevitAPI / RevitAPIUI / RevitAddInUtility 25.0.0.0 -> 27.4.0.0, AdWindows 5.0.3.1 -> 5.4.6.3
//   * ElementId.get_IntegerValue() -> ElementId.get_Value() + conv.i4
//   * ElementId..ctor(int) -> ElementId..ctor(long) with preceding conv.i8
//   * Floor.get_SlabShapeEditor() -> Floor.GetSlabShapeEditor()
//   * SlabShapeEditor.DrawPoint -> AddPoint, DrawSplitLine -> AddSplitLine (when return value is popped)
//   * Curve.Intersect(Curve[, out IntersectionResultArray]) -> TR30Revit2027.RevitCompat.Intersect shims
//   * ParameterFilterRuleFactory.CreateEqualsRule(ElementId, string, bool) -> 2-arg overload (bool popped)
//   * unreachable .NET Reactor junk instructions with null operands -> nop (required for re-serialization)
//   * .NET Reactor self-integrity check method ("is tampered") -> immediate ret
if (args.Length < 4) { Console.WriteLine("usage: Tr30RetargetDn <srcDir> <dstDir> <revitApiDll> <shimDll> [revitVer] [adWindowsVer] [dryRun]"); return 2; }
string srcDir = args[0], dstDir = args[1], revitApiPath = args[2], shimPath = args[3];
string revitVer = args.Length > 4 ? args[4] : "27.4.0.0";
string adVer = args.Length > 5 ? args[5] : "5.4.6.3";
bool dryRun = args.Length > 6 && args[6] == "1";
Console.WriteLine($"src={srcDir}\ndst={dstDir}\nrevitApi={revitApiPath}\nshim={shimPath}\nrevitVer={revitVer} adWindowsVer={adVer} dryRun={dryRun}");

var versionMap = new (string Name, Version NewVer, Version OldVer)[]
{
    ("RevitAPI", Version.Parse(revitVer), new Version(25, 0, 0, 0)),
    ("RevitAPIUI", Version.Parse(revitVer), new Version(25, 0, 0, 0)),
    ("RevitAddInUtility", Version.Parse(revitVer), new Version(25, 0, 0, 0)),
    ("AdWindows", Version.Parse(adVer), new Version(5, 0, 3, 1)),
};

using var apiMod = ModuleDefMD.Load(revitApiPath);
using var shimMod = ModuleDefMD.Load(shimPath);

TypeDef FindType(ModuleDef mod, string fullName) =>
    mod.GetTypes().FirstOrDefault(x => x.FullName == fullName) ?? throw new Exception($"{mod.Name}: type not found: {fullName}");

MethodDef FindMethod(ModuleDef mod, string typeName, string methodName, int paramCount) =>
    FindType(mod, typeName).Methods.FirstOrDefault(x => x.Name == methodName && x.MethodSig.Params.Count == paramCount)
        ?? throw new Exception($"{mod.Name}: method not found: {typeName}::{methodName}/{paramCount}");

var apiGetValue = FindMethod(apiMod, "Autodesk.Revit.DB.ElementId", "get_Value", 0);
var apiGetSlab = FindMethod(apiMod, "Autodesk.Revit.DB.Floor", "GetSlabShapeEditor", 0);
var apiAddPoint = FindMethod(apiMod, "Autodesk.Revit.DB.SlabShapeEditor", "AddPoint", 1);
var apiAddSplitLine = FindMethod(apiMod, "Autodesk.Revit.DB.SlabShapeEditor", "AddSplitLine", 2);
var apiCtorLong = FindType(apiMod, "Autodesk.Revit.DB.ElementId").Methods.First(x => x.Name == ".ctor" && x.MethodSig.Params.Count == 1 && x.MethodSig.Params[0].FullName == "System.Int64");
var apiCreateEquals2 = FindType(apiMod, "Autodesk.Revit.DB.ParameterFilterRuleFactory").Methods
    .First(x => x.Name == "CreateEqualsRule" && x.MethodSig.Params.Count == 2 && x.MethodSig.Params[1].FullName == "System.String");
var shimIntersect1 = FindMethod(shimMod, "TR30Revit2027.RevitCompat", "Intersect", 2);
var shimIntersect2 = FindMethod(shimMod, "TR30Revit2027.RevitCompat", "Intersect", 3);

int changedFiles = 0, errors = 0, skipped = 0;
foreach (var file in Directory.GetFiles(srcDir, "*.dll").OrderBy(x => x))
{
    var fileName = Path.GetFileName(file);
    try
    {
        using var mod = ModuleDefMD.Load(file);
        if (mod.Assembly == null) { skipped++; continue; }

        bool isRevitRelated = mod.GetAssemblyRefs().Any(ar => versionMap.Any(v => v.Name == ar.Name && ar.Version == v.OldVer));
        if (!isRevitRelated) { skipped++; continue; }

        int nRefs = 0, nInt = 0, nFloor = 0, nDrawPoint = 0, nDrawSplit = 0, nOtherObsolete = 0, sanitized = 0;
        int nCtorInt = 0, nCurve1 = 0, nCurve2 = 0, nEqRule = 0;

        // 1) assembly ref versions
        foreach (var ar in mod.GetAssemblyRefs())
            foreach (var v in versionMap)
                if (ar.Name == v.Name && ar.Version == v.OldVer)
                {
                    ar.Version = v.NewVer;
                    nRefs++;
                }

        // 2) instruction rewrites
        var importer = new Importer(mod, ImporterOptions.TryToUseTypeDefs);
        MemberRef ImportMethod(MethodDef md)
        {
            var r = importer.Import(md) as MemberRef;
            if (r == null) throw new Exception("Importer failed for " + md.FullName);
            return r;
        }
        MemberRef refGetValue = null, refGetSlab = null, refAddPoint = null, refAddSplitLine = null;
        MemberRef refCtorLong = null, refCurve1 = null, refCurve2 = null, refCreateEquals2 = null;

        foreach (var type in mod.GetTypes())
            foreach (var method in type.Methods)
            {
                if (!method.HasBody) continue;
                var instrs = method.Body.Instructions;
                for (int i = 0; i < instrs.Count; i++)
                {
                    var ins = instrs[i];
                    if (ins.Operand is not MemberRef mr) continue;
                    if (mr.DeclaringType is not TypeRef tr) continue;
                    string decl = tr.FullName, name = mr.Name.String;

                    // new ElementId(int) -> new ElementId((long)value)
                    if (ins.OpCode.Code == Code.Newobj && decl == "Autodesk.Revit.DB.ElementId" && name == ".ctor" &&
                        mr.MethodSig.Params.Count == 1 && mr.MethodSig.Params[0].ElementType == ElementType.I4)
                    {
                        refCtorLong ??= ImportMethod(apiCtorLong);
                        ins.Operand = refCtorLong;
                        instrs.Insert(i, OpCodes.Conv_I8.ToInstruction());
                        i++;
                        nCtorInt++;
                        continue;
                    }

                    if (ins.OpCode.Code != Code.Call && ins.OpCode.Code != Code.Callvirt) continue;

                    if (decl == "Autodesk.Revit.DB.ElementId" && name == "get_IntegerValue")
                    {
                        refGetValue ??= ImportMethod(apiGetValue);
                        ins.Operand = refGetValue;
                        instrs.Insert(i + 1, OpCodes.Conv_I4.ToInstruction());
                        i++;
                        nInt++;
                    }
                    else if (decl == "Autodesk.Revit.DB.Floor" && name == "get_SlabShapeEditor")
                    {
                        refGetSlab ??= ImportMethod(apiGetSlab);
                        ins.Operand = refGetSlab;
                        nFloor++;
                    }
                    else if (decl == "Autodesk.Revit.DB.SlabShapeEditor" && name == "DrawPoint")
                    {
                        refAddPoint ??= ImportMethod(apiAddPoint);
                        ins.Operand = refAddPoint;
                        nDrawPoint++;
                    }
                    else if (decl == "Autodesk.Revit.DB.SlabShapeEditor" && name == "DrawSplitLine")
                    {
                        if (i + 1 < instrs.Count && instrs[i + 1].OpCode.Code == Code.Pop)
                        {
                            refAddSplitLine ??= ImportMethod(apiAddSplitLine);
                            ins.Operand = refAddSplitLine;
                            nDrawSplit++;
                        }
                        else
                        {
                            Console.WriteLine($"[WARN] {fileName}: DrawSplitLine return value used in {type.FullName}::{method.Name}");
                            nOtherObsolete++;
                        }
                    }
                    else if (decl == "Autodesk.Revit.DB.Curve" && name == "Intersect")
                    {
                        int pc = mr.MethodSig.Params.Count;
                        if (pc == 1)
                        {
                            refCurve1 ??= ImportMethod(shimIntersect1);
                            ins.OpCode = OpCodes.Call;
                            ins.Operand = refCurve1;
                            nCurve1++;
                        }
                        else if (pc == 2)
                        {
                            refCurve2 ??= ImportMethod(shimIntersect2);
                            ins.OpCode = OpCodes.Call;
                            ins.Operand = refCurve2;
                            nCurve2++;
                        }
                    }
                    else if (decl == "Autodesk.Revit.DB.ParameterFilterRuleFactory" && name == "CreateEqualsRule" && mr.MethodSig.Params.Count == 3)
                    {
                        // stack: ElementId, string, bool -> pop bool, call 2-arg (case-sensitive) overload
                        refCreateEquals2 ??= ImportMethod(apiCreateEquals2);
                        ins.Operand = refCreateEquals2;
                        instrs.Insert(i, OpCodes.Pop.ToInstruction());
                        i++;
                        nEqRule++;
                    }
                }
            }

        // count remaining refs to removed WireMaterial API
        int wireRefs = 0;
        foreach (var type in mod.GetTypes())
            foreach (var m in type.Methods)
            {
                if (!m.HasBody) continue;
                foreach (var ins in m.Body.Instructions)
                    if (ins.Operand is MemberRef r && r.DeclaringType is TypeRef tr &&
                        ((tr.FullName == "Autodesk.Revit.DB.Electrical.ElectricalSetting" && r.Name == "get_WireMaterialTypes") ||
                         tr.FullName == "Autodesk.Revit.DB.Electrical.WireMaterialTypeSet"))
                        wireRefs++;
            }

        // 2b) neutralize .NET Reactor self-integrity check ("<assembly> is tampered.") so the rewritten
        //     assembly can load. The check is a parameterless void method containing the ldstr "tampered".
        int tamperPatched = 0;
        foreach (var type in mod.GetTypes())
            foreach (var m in type.Methods)
            {
                if (!m.HasBody) continue;
                bool hasTamper = false;
                foreach (var ins in m.Body.Instructions)
                    if (ins.OpCode.Code == Code.Ldstr && ((ins.Operand as string) ?? "").IndexOf("tampered", StringComparison.OrdinalIgnoreCase) >= 0)
                    { hasTamper = true; break; }
                if (hasTamper && m.MethodSig != null && m.MethodSig.RetType.FullName == "System.Void" && m.MethodSig.Params.Count == 0)
                {
                    var nb = new CilBody();
                    nb.Instructions.Add(OpCodes.Ret.ToInstruction());
                    m.Body = nb;
                    tamperPatched++;
                }
            }

        // keep original maxstack (obfuscated control flow can confuse dnlib's stack calculator)
        foreach (var type in mod.GetTypes())
            foreach (var m in type.Methods)
                if (m.HasBody) m.Body.KeepOldMaxStack = true;

        // 3) sanitize unreachable null-operand junk (leaves of .NET Reactor dead branches)
        foreach (var type in mod.GetTypes())
            foreach (var m in type.Methods)
            {
                if (!m.HasBody) continue;
                foreach (var ins in m.Body.Instructions)
                    if (ins.Operand == null && ins.OpCode.OperandType != OperandType.InlineNone)
                    {
                        ins.OpCode = OpCodes.Nop;
                        ins.Operand = null;
                        sanitized++;
                    }
            }

        // PreserveRids writer requires a non-null resolution scope on every TypeRef; a few obfuscator-junk
        // TypeRef rows have none, so point them at this module (they are not referenced by real code).
        int nullScopeFixed = 0;
        foreach (var tr in mod.GetTypeRefs())
            if (tr.ResolutionScope == null) { tr.ResolutionScope = mod; nullScopeFixed++; }

        changedFiles++;
        Console.WriteLine($"[OK] {fileName,-34} refs={nRefs,2} intVal={nInt,3} ctorInt={nCtorInt,3} curve1={nCurve1,2} curve2={nCurve2,3} eqRule={nEqRule} floor={nFloor,2} drawPoint={nDrawPoint,2} drawSplit={nDrawSplit,2} wireRefs={wireRefs,2} sanitized={sanitized} tamper={tamperPatched}");

        if (!dryRun)
        {
            Directory.CreateDirectory(dstDir);
            string outPath = Path.Combine(dstDir, fileName);
            var opts = new ModuleWriterOptions(mod);
            opts.MetadataOptions.Flags |= MetadataFlags.PreserveRids | MetadataFlags.PreserveAll | MetadataFlags.KeepOldMaxStack;
            mod.Write(outPath, opts);
        }
    }
    catch (BadImageFormatException)
    {
        skipped++; // native DLL
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[ERR] {fileName}: {ex.GetType().Name}: {ex.Message}");
        errors++;
    }
}
Console.WriteLine($"changedFiles={changedFiles} skipped={skipped} errors={errors}");
return errors == 0 ? 0 : 1;
