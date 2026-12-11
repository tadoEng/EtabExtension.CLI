// TEST ONLY: ETABSv1 stub. Member signatures are copied from the installed ETABSv1.dll (ETABS 23.3).
// FakeControl is the test's hook into the host's attach (CM-1c): the tests build the model behind it.
#pragma warning disable CS1591

namespace ETABSv1
{
    public interface cHelper
    {
        cOAPI GetObjectProcess(string typeName, int pid);
        cOAPI GetObject(string typeName);
        cOAPI CreateObject(string fullPath);
        cOAPI CreateObjectProgID(string progID);
    }

    /// <summary>TEST ONLY. Set by the tests: what the host's attach reaches, and the shared call log.</summary>
    public static class FakeControl
    {
        /// <summary>Receives "Helper..ctor" and "cHelper.GetObjectProcess" in call order.</summary>
        public static System.Action<string> Log { get; set; }

        /// <summary>The object GetObjectProcess returns for (typeName, pid); null means no ETABS answers.</summary>
        public static System.Func<string, int, cOAPI> Attach { get; set; }
    }

    public class Helper : cHelper
    {
        public Helper()
        {
            FakeControl.Log?.Invoke("Helper..ctor");
        }

        public cOAPI GetObjectProcess(string typeName, int pid)
        {
            FakeControl.Log?.Invoke("cHelper.GetObjectProcess");
            return FakeControl.Attach != null ? FakeControl.Attach(typeName, pid) : throw new System.NotSupportedException("fake: no attach target");
        }

        public cOAPI GetObject(string typeName) => throw new System.NotSupportedException("fake");
        public cOAPI CreateObject(string fullPath) => throw new System.NotSupportedException("fake");
        public cOAPI CreateObjectProgID(string progID) => throw new System.NotSupportedException("fake");
    }

    public interface cOAPI
    {
        cSapModel SapModel { get; }
        int ApplicationExit(bool FileSave);
        int ApplicationStart();
        int Hide();
        int Unhide();
        int SetAsActiveObject();
        int UnsetAsActiveObject();
        int InternalExec(int operation);
        double GetOAPIVersionNumber();
        bool Visible();
    }

    public interface cSapModel
    {
        cGridSys GridSys { get; }
        cSpandrelLabel SpandrelLabel { get; }
        cLoadPatterns LoadPatterns { get; }
        cLoadCases LoadCases { get; }
        cCombo RespCombo { get; }
        cAnalyze Analyze { get; }
        cAnalysisResults Results { get; }
        cDatabaseTables DatabaseTables { get; }
        cDesignConcrete DesignConcrete { get; }
        cDetailing Detailing { get; }
        cFile File { get; }
        cAreaObj AreaObj { get; }
        cPointObj PointObj { get; }
        cPropArea PropArea { get; }
        cPierLabel PierLabel { get; }
        cFrameObj FrameObj { get; }
        cPropFrame PropFrame { get; }
        cPropMaterial PropMaterial { get; }
        cStory Story { get; }
        cView View { get; }
        string GetModelFilename(bool IncludePath = true);
        int GetPresentUnits_2(ref eForce forceUnits, ref eLength lengthUnits, ref eTemperature temperatureUnits);
        int SetPresentUnits_2(eForce forceUnits, eLength lengthUnits, eTemperature temperatureUnits);
        int SetPresentUnits(eUnits Units);
        bool GetModelIsLocked();
        int SetModelIsLocked(bool Lockit);
        int SetProjectInfo(string Item, string Data);
        cSelect SelectObj { get; }
        cFuture Future { get; }
        int InitializeNewModel(eUnits Units = eUnits.kip_in_F);
        eUnits GetDatabaseUnits();
        int GetVersion(ref string Version, ref double MyVersionNumber);
    }

    public interface cFuture { int SetValue(string Name, double Value); }
    public interface cSelect { int ClearSelection(); }

    public interface cView
    {
        int RefreshView(int Window = 0, bool Zoom = true);
        int RefreshWindow(int Window = 0);
    }

    public interface cGridSys
    {
        int SetGridSys ( string Name , double x , double y , double RZ );
        int GetGridSys ( string Name , ref double x , ref double y , ref double RZ );
        int GetNameList ( ref int NumberNames , ref string[] MyName );
    }

    public interface cSpandrelLabel
    {
        int SetSpandrel ( string Name , bool IsMultiStory );
        int GetSpandrel ( string Name , ref bool IsMultiStory );
        int GetNameList ( ref int NumberNames , ref string[] MyName , ref bool[] IsMultiStory );
    }

    public interface cAutoSeismic
    {
        int SetASCE716_1 ( string Name , ref bool[] nDir , double Eccen , int PeriodFlag , int CtType , double UserT , bool UserZ , double TopZ , double BottomZ , double R , double Omega , double Cd , double I , double Ss , double S1 , double TL , int SiteClass , double Fa , double Fv );
        int GetASCE716_1 ( string Name , ref bool[] nDir , ref double Eccen , ref int PeriodFlag , ref int CtType , ref double UserT , ref bool UserZ , ref double TopZ , ref double BottomZ , ref double R , ref double Omega , ref double Cd , ref double I , ref double Ss , ref double S1 , ref double TL , ref int SiteClass , ref double Fa , ref double Fv );
    }

    public interface cLoadPatterns
    {
        cAutoSeismic AutoSeismic { get; }
        int Add(string Name, eLoadPatternType MyType, double SelfWTMultiplier = 0, bool AddAnalysisCase = true);
        int Delete(string Name);
    }

    public enum eLoadCaseType { LinearStatic = 1, Modal = 3, ResponseSpectrum = 4 }

    public interface cLoadCases
    {
        int GetTypeOAPI(string Name, ref eLoadCaseType CaseType, ref int SubType);
        cCaseModalEigen ModalEigen { get; }
        cCaseStaticLinear StaticLinear { get; }
        cCaseResponseSpectrum ResponseSpectrum { get; }
        int Delete(string Name);
    }

    public interface cCaseModalEigen { int SetCase(string Name); }
    public interface cCaseStaticLinear
    {
        int SetCase(string Name);
        int SetLoads(string Name, int NumberLoads, ref string[] LoadType, ref string[] LoadName, ref double[] SF);
        int GetLoads(string Name, ref int NumberLoads, ref string[] LoadType, ref string[] LoadName, ref double[] SF);
    }
    public interface cCaseResponseSpectrum
    {
        int SetEccentricity(string Name, double Eccen);
        int GetEccentricity(string Name, ref double Eccen);
        int SetCase(string Name);
        int SetLoads(string Name, int NumberLoads, ref string[] LoadName, ref string[] Func, ref double[] SF, ref string[] CSys, ref double[] Ang);
        int GetLoads(string Name, ref int NumberLoads, ref string[] LoadName, ref string[] Func, ref double[] SF, ref string[] CSys, ref double[] Ang);
    }
    public interface cAnalysisResults
    {
        cAnalysisResultsSetup Setup { get; }
        int BaseReact(ref int NumberResults, ref string[] LoadCase, ref string[] StepType, ref double[] StepNum,
            ref double[] FX, ref double[] FY, ref double[] FZ, ref double[] MX, ref double[] ParamMy, ref double[] MZ,
            ref double GX, ref double GY, ref double GZ);
    }
    public interface cAnalysisResultsSetup
    {
        int DeselectAllCasesAndCombosForOutput();
        int SetCaseSelectedForOutput(string Name, bool Selected = true);
    }
    public interface cCombo { int Add(string Name, int ComboType); }
    public enum eLoadPatternType { Dead = 1 }

    public interface cFile
    {
        int OpenFile(string FileName);
        int Save(string FileName = "");
        int NewBlank();
        int NewGridOnly(int NumberStorys, double TypicalStoryHeight, double BottomStoryHeight, int NumberLinesX, int NumberLinesY, double SpacingX, double SpacingY);
        int ExportFile(string FileName, eFileTypeIO FileType);
        int GetFilePath(ref string FilePath);
    }

    public interface cAnalyze
    {
        int SetRunCaseFlag(string Name, bool Run, bool All = false);
        int GetCaseStatus(ref int NumberItems, ref string[] CaseName, ref int[] Status);
        int GetRunCaseFlag(ref int NumberItems, ref string[] CaseName, ref bool[] Run);
        int RunAnalysis();
        int CreateAnalysisModel();
        int DeleteResults(string Name, bool All = false);
        int MergeAnalysisResults(string SourceFileName);
        int ModifyUndeformedGeometry(string CaseName, double SF, int Stage = -1, bool Original = false);
        int ModifyUndeformedGeometryModeShape(string CaseName, int Mode, double MaxDispl, int Direction, bool Original = false);
        int GetActiveDOF(ref bool[] DOF);
        int SetActiveDOF(ref bool[] DOF);
    }

    public interface cStory
    {
        int GetStories_2(ref double BaseElevation, ref int NumberStories, ref string[] StoryNames, ref double[] StoryElevations, ref double[] StoryHeights, ref bool[] IsMasterStory, ref string[] SimilarToStory, ref bool[] SpliceAbove, ref double[] SpliceHeight, ref int[] color);
        int SetStories_2(double BaseElevation, int NumberStories, ref string[] StoryNames, ref double[] StoryHeights, ref bool[] IsMasterStory, ref string[] SimilarToStory, ref bool[] SpliceAbove, ref double[] SpliceHeight, ref int[] color);
        int GetNameList(ref int NumberNames, ref string[] MyName);
        int GetHeight(string Name, ref double Height);
        int GetElevation(string Name, ref double Elevation);
    }

    public interface cPropMaterial
    {
        int SetMaterial(string Name, eMatType MatType, int Color = -1, string Notes = "", string GUID = "");
        int AddMaterial(ref string Name, eMatType MatType, string Region, string Standard, string Grade, string UserName = "");
        int GetMaterial(string Name, ref eMatType MatType, ref int Color, ref string Notes, ref string GUID);
        int GetNameList(ref int NumberNames, ref string[] MyName, eMatType MatType = (eMatType)0);
        int GetMPUniaxial(string Name, ref double E, ref double A, double Temp = 0);
        int GetTypeOAPI(string Name, ref eMatType MatType, ref int SymType);
        int SetMPUniaxial(string Name, double E, double A, double Temp = 0);
        int SetMPIsotropic(string Name, double E, double U, double A, double Temp = 0);
        int SetOConcrete_1(string Name, double Fc, bool IsLightweight, double FcsFactor, int SSType, int SSHysType, double StrainAtFc, double StrainUltimate, double FinalSlope, double FrictionAngle = 0, double DilatationalAngle = 0, double Temp = 0);
    }

    public interface cPropFrame
    {
        int SetRebarBeam ( string Name , string MatPropLong , string MatPropConfine , double CoverTop , double CoverBot , double TopLeftArea , double TopRightArea , double BotLeftArea , double BotRightArea );
        int GetRebarBeam ( string Name , ref string MatPropLong , ref string MatPropConfine , ref double CoverTop , ref double CoverBot , ref double TopLeftArea , ref double TopRightArea , ref double BotLeftArea , ref double BotRightArea );
        int SetCircle ( string Name , string MatProp , double T3 , int Color = -1, string Notes = "", string GUID = "" );
        int GetCircle ( string Name , ref string FileName , ref string MatProp , ref double T3 , ref int Color , ref string Notes , ref string GUID );
        int SetRectangle(string Name, string MatProp, double T3, double T2, int Color = -1, string Notes = "", string GUID = "");
        int GetRectangle(string Name, ref string FileName, ref string MatProp, ref double T3, ref double T2, ref int Color, ref string Notes, ref string GUID);
        int ImportProp(string Name, string MatProp, string FileName, string PropName, int Color = -1, string Notes = "", string GUID = "");
        int GetNameList(ref int NumberNames, ref string[] MyName, eFramePropType PropType = (eFramePropType)0);
        int GetTypeOAPI(string Name, ref eFramePropType PropType);
        int SetModifiers(string Name, ref double[] Value);
    }

    public interface cFrameObj
    {
        int SetReleases(string Name, ref bool[] II, ref bool[] JJ, ref double[] StartValue, ref double[] EndValue, eItemType ItemType = eItemType.Objects);
        int Delete(string Name, eItemType ItemType = eItemType.Objects);
        int SetSpandrel ( string Name , string SpandrelName , eItemType ItemType = eItemType.Objects );
        int GetSpandrel ( string Name , ref string SpandrelName );
        int GetNameListOnStory ( string StoryName , ref int NumberNames , ref string[] MyName );
        int AddByCoord(double XI, double YI, double ZI, double XJ, double YJ, double ZJ, ref string Name, string PropName = "Default", string UserName = "", string CSys = "Global");
        int GetNameList(ref int NumberNames, ref string[] MyName);
        int Count(string MyType = "All");
        int SetSection(string Name, string PropName, eItemType ItemType = eItemType.Objects, double SVarRelStartLoc = 0, double SVarTotalLength = 0);
        int GetSection(string Name, ref string PropName, ref string SAuto);
        int GetLabelFromName(string Name, ref string Label, ref string Story);
        int GetDesignOrientation(string Name, ref eFrameDesignOrientation DesignOrientation);
        int GetGUID(string Name, ref string GUID);
        int SetLocalAxes(string Name, double Ang, eItemType ItemType = eItemType.Objects);
    }

    public interface cPropArea
    {
        int GetNameList(ref int NumberNames, ref string[] MyName, int PropType = 0);
    }

    public interface cPointObj
    {
        int Count ();
        int GetNameListOnStory ( string StoryName , ref int NumberNames , ref string[] MyName );
        int GetLabelFromName(string Name, ref string Label, ref string Story);
        int GetDiaphragm(string Name, ref eDiaphragmOption DiaphragmOption, ref string DiaphragmName);
    }

    public interface cAreaObj
    {
        int SetGroupAssign(string Name, string GroupName, bool Remove = false, eItemType ItemType = eItemType.Objects);
        int SetProperty ( string Name , string PropName , eItemType ItemType = eItemType.Objects );
        int SetSpandrel ( string Name , string SpandrelName , eItemType ItemType = eItemType.Objects );
        int GetSpandrel ( string Name , ref string SpandrelName );
        int Count ();
        int GetNameList(ref int NumberNames, ref string[] MyName);
        int GetNameListOnStory ( string StoryName , ref int NumberNames , ref string[] MyName );
        int GetLabelFromName(string Name, ref string Label, ref string Story);
        int GetProperty(string Name, ref string PropName);
        int GetDesignOrientation(string Name, ref eAreaDesignOrientation DesignOrientation);
    }

    public interface cPierLabel
    {
        int GetNameList(ref int NumberNames, ref string[] MyName);
    }

    public interface cDatabaseTables
    {
        int GetTableForDisplayCSVFile(string TableKey, ref string[] FieldKeyList, string GroupName, ref int TableVersion, string csvFilePath, string sepChar = ",");
        int GetTableForEditingCSVFile(string TableKey, string GroupName, ref int TableVersion, string csvFilePath, string sepChar = ",");
        int SetTableForEditingCSVFile(string TableKey, ref int TableVersion, string csvFilePath, string sepChar = ",");
        int ShowTablesInExcel(ref string[] TableKeyList, int WindowHandle);
        int GetTableForEditingArray(string TableKey, string GroupName, ref int TableVersion, ref string[] FieldsKeysIncluded, ref int NumberRecords, ref string[] TableData);
        int SetTableForEditingArray(string TableKey, ref int TableVersion, ref string[] FieldsKeysIncluded, int NumberRecords, ref string[] TableData);
        int SetTableForEditingCSVString(string TableKey, ref int TableVersion, ref string CSVString);
        int ApplyEditedTables(bool FillImportLog, ref int NumFatalErrors, ref int NumErrorMsgs, ref int NumWarnMsgs, ref int NumInfoMsgs, ref string ImportLog);
        int CancelTableEditing();
        int GetTableForDisplayArray(string TableKey, ref string[] FieldKeyList, string GroupName, ref int TableVersion, ref string[] FieldsKeysIncluded, ref int NumberRecords, ref string[] TableData);
        int GetTableForDisplayXMLString(string TableKey, ref string[] FieldKeyList, string GroupName, bool IncludeSchema, ref int TableVersion, ref string XMLTableData);
        int GetAllFieldsInTable(string TableKey, ref int TableVersion, ref int NumberFields, ref string[] FieldKey, ref string[] FieldName, ref string[] Description, ref string[] UnitsString, ref bool[] IsImportable);
        int GetAvailableTables(ref int NumberTables, ref string[] TableKey, ref string[] TableName, ref int[] ImportType);
    }

    public interface cDesignConcrete
    {
        int StartDesign();
        int GetCode(ref string CodeName);
        int SetCode(string CodeName);
    }

    public interface cDetailing
    {
        int StartDetailing(bool OverwriteExisting);
    }

    public enum eFrameDesignOrientation { Column = 1, Beam = 2, Brace = 3, Null = 4, Other = 5 }
    public enum eAreaDesignOrientation { Wall = 1, Floor = 2, Ramp_DO_NOT_USE = 3, Null = 4, Other = 5 }
    public enum eDiaphragmOption { Disconnect = 1, FromShellObject = 2, DefinedDiaphragm = 3 }
    public enum eForce { NotApplicable = 0, lb = 1, kip = 2, N = 3, kN = 4, kgf = 5, tonf = 6 }
    public enum eLength { NotApplicable = 0, inch = 1, ft = 2, micron = 3, mm = 4, cm = 5, m = 6 }
    public enum eTemperature { NotApplicable = 0, F = 1, C = 2 }
    public enum eUnits { lb_in_F = 1, lb_ft_F = 2, kip_in_F = 3, kip_ft_F = 4, kN_mm_C = 5, kN_m_C = 6, kgf_mm_C = 7, kgf_m_C = 8, N_mm_C = 9, N_m_C = 10, Ton_mm_C = 11, Ton_m_C = 12, kN_cm_C = 13, kgf_cm_C = 14, N_cm_C = 15, Ton_cm_C = 16 }
    public enum eMatType { Steel = 1, Concrete = 2, NoDesign = 3, Aluminum = 4, ColdFormed = 5, Rebar = 6, Tendon = 7, Masonry = 8 }
    public enum eItemType { Objects = 0, Group = 1, SelectedObjects = 2 }
    public enum eFileTypeIO { TextFile = 1, DBTablesExcel = 2, DBTablesAccess = 3, DBTablesText = 4, DBTablesXML = 5 }
    public enum eFramePropType { I = 1, Channel = 2, T = 3, Angle = 4, DblAngle = 5, Box = 6, Pipe = 7, Rectangular = 8, Circle = 9, General = 10 }
}
