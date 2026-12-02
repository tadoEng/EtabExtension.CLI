# CM-1 checkpoint A0: Roslyn probe

Date: 2026-12-03. Probe: `probes/cm1-a0` (not in the solution; run with
`dotnet run --project probes/cm1-a0 -- "<ETABSv1.dll>" all`). ETABS was never started or attached:
every ETABS call in the probe goes to a `DispatchProxy` that implements the REAL ETABSv1 interfaces.

**Result: the approach works.** 12 of 12 call shapes ran identically before and after instrumentation,
with one entry receipt before and one completion receipt after every ETABS call. STOP 3 did not fire.
Two findings change the card's wording (marked **deviation**).

## Inputs

| Item | Value |
| --- | --- |
| Runtime | .NET 10.0.2 |
| Roslyn | `Microsoft.CodeAnalysis.CSharp.Scripting` 5.0.0 |
| API DLL | `C:\Program Files\Computers and Structures\ETABS 23\ETABSv1.dll` |
| Assembly identity | `ETABSv1, Version=1.0.0.0, Culture=neutral, PublicKeyToken=453d728ef24c6f5e`; file version 2.16.0.0 (ETABS 23.3) |

## 1. ETABSv1 metadata, as Roslyn reads it

- **Types:** 202 public types = 143 interfaces + 58 enums + 1 class (`Helper`).
- **Members:** 1343 interface methods and 126 properties. No property has a setter, and there are no events.
- **Parameters:** 7146 in total: 4142 `ref`, **0 `out`**, 0 `in`, 599 optional, 0 `params` arrays.
- **Overloads:** 0 overloaded method names. The largest method has 39 parameters.
- **Returns:**
  - 1317 return `int`;
  - 2 return `void` (`cPluginCallback.Finish`, `cPluginContract.Main`);
  - 24 return something else (the `cHelper` factories, `GetOAPIVersionNumber`, `Visible`,
    `GetDatabaseUnits`, `GetPresentUnits`, the model file name and path, `GetModelIsLocked`,
    `GetPresentCoordSystem`, and the design `GetResultsAvailable` / `GetDetailingAvailable`).
- **Inheritance:** no interface has a base interface.

So the instrumentation never meets an `out` argument, an overload set or a `params` array on an ETABS
member. With no overloads, a member name identifies the member, which is what the policy files key on.

## 2. Run-time assembly identity (STOP 3)

The host loads ETABSv1 into the default load context. A script compiled against the same path binds to
the **same `Assembly` object**, with or without `InteractiveAssemblyLoader.RegisterDependency`. In both
cases the script produced 0 diagnostics, its ETABSv1 is the host's object, and the location is the
installed path. STOP 3 (two ETABSv1 identities) did not occur.

## 3. Closed reference set

References: System.Private.CoreLib, System.Runtime, System.Collections, System.Linq, netstandard, the
host API assembly and ETABSv1 at the request's path. Metadata and source resolvers both refuse.

| Probe | Outcome |
| --- | --- |
| `System.IO.File` | compiles: it lives in CoreLib, so the **walk** must deny it |
| `System.Reflection.Emit.AssemblyBuilder` | compiles (CoreLib); the walk must deny it |
| `System.Net.Http.HttpClient` | CS1069 (forwarded, not referenced) |
| `System.Diagnostics.Process` | CS1069 |
| `System.Console` | CS1069 |
| `Microsoft.Win32.Registry` (ETABSv1's own dependency, left out) | CS0234 |
| `#r` after the prelude | CS7009 |
| `#load` after the prelude | CS8098 |
| `unsafe` block | CS0227 |
| ETABSv1 use with the closed set | compiles, with no CS0012 |
| `Helper` (uses Registry internally) | compiles |

Conclusion: the closed set is a first fence only. Anything CoreLib carries compiles, so the symbol walk
is the real control. CM-1a's `SymbolWalker` and its tests T2, T3 and T23 cover it.

## 4. Prelude placement (**deviation** from card §6 step 2)

| Shape | Outcome |
| --- | --- |
| prelude, then `#line 1`, then the user text, in ONE submission; the user code starts with `using` | **CS1529**: a `using` must come first |
| prelude as its own submission, user code as the next (`ContinueWith`) | compiles and runs |
| chained form, error planted on user line 3 | CS0103 reported at line 3 |

The prelude `ETABSv1.cSapModel SapModel = (ETABSv1.cSapModel)__sap;` is therefore its own script
submission, and the user's code is a second submission chained to it. The user's text is its own syntax
tree, so diagnostics carry the user's line numbers with no `#line` directive. T8 pins this.

## 5. Helpers

`Log` comes through the globals object. `SapModel` comes from the prelude cast of an `object` global
(`__sap`). One probe run (shape 0) returned the same value before and after instrumentation, with one
entry receipt and one completion receipt.

## 6. Call shapes: instrumentation by per-call-site wrapper

**Shape.** Each ETABS call site `r.M(a, ref b)` is rewritten to `__W.cN(r, a, ref b)`. Here `__W` is a
static class appended to the script, with one method per call site:

```csharp
public static int c2(ETABSv1.cFrameObj r, ref int a0, ref string[] a1)
{
    var t = __Observe.Enter(2, 1);
    try { var v = r.GetNameList(ref a0, ref a1); __Observe.Status(t, v); return v; }
    catch (System.Exception e) { __Observe.Threw(t, e); throw; }
}
```

C# evaluates the receiver and the arguments, including a `ref` element index, **before** it calls the
wrapper. The entry receipt is therefore the last thing that happens before the ETABS call.

**Method.** Each shape ran twice, original and instrumented. The trace with the receipts removed had to
be equal, and the receipts had to show one entry right before each call and one completion after it.

| # | Shape | Result |
| --- | --- | --- |
| 0 | helpers (`Log`, `SapModel` from the prelude) | equal, receipted |
| 1 | value arguments, optional arguments left out (`SetMaterial`) | equal, receipted |
| 2 | `ref` arguments, values read back (`GetNameList`) | equal, receipted |
| 3 | evaluation order: side-effecting values, `ref arr[I()]`, named optional arguments out of order (`AddByCoord`) | equal; index evaluated before the entry |
| 4 | nested `A(B())` with a chained receiver | equal, 3 calls receipted |
| 5 | throwing call (the fake changes, then throws `COMException`); the script catches it | equal; `threw` receipt |
| 6 | `int` DATA return (`cFrameObj.Count`) | equal; recorded as data |
| 7 | call inside a LINQ lambda, `ref` to lambda locals | equal; one call site, 2 calls |
| 8 | `ref` PARAMETER of a script local function forwarded to ETABS | equal, receipted |
| 9 | call inside an instance method of a script class | equal, receipted |
| 10 | 8 `ref` arrays + non-zero status 3 (`GetStories`) | equal; `status=3` |
| 11 | short circuit and side effects around the call | equal, receipted |

Tried 12, equal and fully receipted 12, failed 0.

**What failed: the card's candidate thunk `__Observe.Invoke(id, line, () => call)`** (3 compile probes):

- a `ref` local captured in the lambda compiles;
- a `ref` PARAMETER forwarded into the lambda (shape 8) gives **CS1628**, so the thunk cannot express shape 8;
- the shape 3 order compiles but is **wrong**: the `ref` index is evaluated inside the thunk, after the
  entry receipt.

The wrapper shape fixes both, so CM-1b uses it. The `out` shape cannot occur (0 `out` parameters). CM-1b
must refuse conditional access (`?.`) on an ETABS receiver, because a wrapper would evaluate the receiver
unconditionally.

## 7. What CM-1a takes from A0

- The chained prelude (section 4) is used in `ScriptCompiler.Compile`.
- The closed set is a fence, not the control (section 3): the walk denies the CoreLib types by symbol.
- The member policy rows rely on the no-overload fact (section 1).
- Instrumentation (section 6) belongs to CM-1b; CM-1a has no rewriter, no run and no attach.
