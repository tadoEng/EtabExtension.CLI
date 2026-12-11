// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

namespace EtabExtension.ScriptHost.Compile;

/// <summary>The 19 families of <c>denied[].family</c> (CM-1 card §6.3), ALL decided before any attach (CM1-M1).</summary>
public enum DenyFamily
{
    // ETABS families, generated into denied-members.v23.json
    EtabsFile,
    EtabsApplication,
    EtabsDesign,
    EtabsAnalysisRun,
    EtabsModelLock,
    EtabsUnits,
    EtabsExternalExecution,
    EtabsOptions,
    EtabsSelection,
    EtabsModelMutation,
    EtabsTableEditing,

    // Reserved for older receipts issued under the reviewed-row policy.
    EtabsUnclassified,

    // 9 families of §6.2 (spec §5.3)
    FileSystem,
    Reflection,
    LateBinding,
    Process,
    Threading,
    Network,
    Interop,
    Environment,
    Other,

    // the family limit (§5.3 row 3)
    ApiFamilyOutsideIntent,

    // DeniedSyntax items that belong to no family above
    Syntax,
}

/// <summary>The 26 API families every ETABSv1 interface maps to (§6.3, <see cref="ApiFamilies"/>).</summary>
public enum ApiFamily
{
    Story,
    Grid,
    Material,
    FrameSection,
    AreaProperty,
    OtherProperty,
    PointObject,
    FrameObject,
    AreaObject,
    LinkTendonObject,
    Label,
    Diaphragm,
    Group,
    LoadPattern,
    LoadCase,
    Function,
    Combo,
    Tables,
    Select,
    Edit,
    View,
    Options,
    Results,
    Analysis,
    Design,
    Application,
    Model,
}

/// <summary>The closed list of documented effects of a member (CM1-L1); used in member metadata.</summary>
public enum EffectClass
{
    ModelData,
    File,
    ExternalExecution,
    Attach,
    Lifecycle,
    Analysis,
    Design,
    Unclassified,
    ViewOnly,
}

/// <summary>What a member's return value means (CM1-L4); never inferred from <c>Int32</c>.</summary>
public enum ReturnClass
{
    CsiStatus,
    Data,
    Void,
}

/// <summary>Whether a reviewed member requires write intent (replaces r0's name rule).</summary>
public enum MemberAccess
{
    Read,
    Write,
}

/// <summary>The reasons for a run-time table-guard trip (<c>observed.tableGuard.reason</c>), set by <see cref="Receipts"/>.</summary>
public enum TableGuardReason
{
    UnknownKey,
    UnknownField,
    FamilyOutsideIntent,
    RowIdentityChanged,
    TrustedReadFailed,
    UnknownGridSystem,
    DuplicateGridLineId,
    NewRowInvalid,
    NewRowLimitExceeded,
    UnknownAreaObject,
    UnknownLoadSet,
    DuplicateAreaAssignment,
    DeniedKey,
}

/// <summary>The 12 items of <c>DeniedSyntax</c> (§6.2).</summary>
public enum DeniedSyntaxKind
{
    Dynamic,
    Unsafe,
    PointerType,
    Fixed,
    Stackalloc,
    Extern,
    Attribute,
    ReferenceDirective,
    LoadDirective,
    Await,
    Lock,
    Finalizer,
}
