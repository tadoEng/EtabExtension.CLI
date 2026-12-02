// CM-1 probe A0 entry point. NOT product code. Never starts or attaches to ETABS.
var dll = args.Length > 0 ? args[0] : @"C:\Program Files\Computers and Structures\ETABS 23\ETABSv1.dll";
var stage = args.Length > 1 ? args[1] : "all";
Console.WriteLine($"# CM-1 A0 probe; DLL {dll}; runtime {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}");
if (stage is "all" or "meta")
    MetadataProbe.Run(dll, ["cFrameObj.GetNameList", "cFrameObj.Count", "cFrameObj.AddByCoord", "cFrameObj.SetSection", "cPropMaterial.SetMaterial", "cStory.GetStories", "cSapModel.GetModelFilename", "cFrameObj.GetSection", "cSapModel.GetPresentUnits_2", "cSapModel.SetPresentUnits_2", "cDatabaseTables.SetTableForEditingArray", "cDatabaseTables.GetTableForEditingArray", "cDatabaseTables.ApplyEditedTables"]);
if (stage is "all" or "scripts")
    await ScriptProbe.Run(dll);
