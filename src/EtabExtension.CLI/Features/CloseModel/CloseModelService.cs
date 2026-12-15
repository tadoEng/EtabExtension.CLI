// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using EtabExtension.CLI.Features.CloseModel.Models;
using EtabExtension.CLI.Shared.Common;
using EtabExtension.CLI.Shared.Infrastructure.Etabs;
using EtabSharp.Core;
using ETABSv1;

namespace EtabExtension.CLI.Features.CloseModel;

public class CloseModelService : ICloseModelService
{
    public async Task<Result<CloseModelData>> CloseModelAsync(bool save)
    {
        await Task.CompletedTask;

        ETABSApplication? app = null;
        try
        {
            app = ETABSWrapper.Connect();
            if (app is null)
                return Result.Fail<CloseModelData>("ETABS is not running.");

            return CloseOnApp(app, save);
        }
        catch (Exception ex)
        {
            return Result.Fail<CloseModelData>($"ETABS COM error: {ex.Message}");
        }
        finally
        {
            app?.Dispose(); // Mode A: release COM only — ETABS keeps running
        }
    }

    public Task<Result<CloseModelData>> CloseModelOnAppAsync(ETABSApplication app, bool save)
    {
        try { return Task.FromResult(CloseOnApp(app, save)); }
        catch (Exception ex) { return Task.FromResult(Result.Fail<CloseModelData>($"ETABS COM error: {ex.Message}")); }
    }

    private static Result<CloseModelData> CloseOnApp(ETABSApplication app, bool save)
    {
        return CompleteClose(
            EtabsCurrentModelPath.Read(app),
            save,
            path =>
            {
                Console.Error.WriteLine("ℹ Saving...");
                var saveRet = app.Model.Files.SaveFile(path);
                if (saveRet == 0)
                {
                    Console.Error.WriteLine("✓ Saved");
                }
                return saveRet;
            },
            units =>
            {
                // InitializeNewModel() confirmed: clears workspace without triggering
                // Save dialog even on modified models. Rust decides save/no-save.
                var initRet = app.Model.ModelInfo.InitializeNewModel(units);
                if (initRet == 0)
                {
                    Console.Error.WriteLine("✓ Workspace cleared");
                }
                return initRet;
            });
    }

    /// <summary>Closes an identified model or clears a verified empty workspace.</summary>
    internal static Result<CloseModelData> CompleteClose(
        ModelPathReading current,
        bool save,
        Func<string, int> saveFile,
        Func<eUnits, int> initializeNewModel)
    {
        if (current.State == ModelPathState.Unverified)
            return Result.Fail<CloseModelData>(current.IdentityError());

        var currentFile = current.FilePath;
        Console.Error.WriteLine(
            $"ℹ Currently open: {(currentFile is null ? "(none)" : Path.GetFileName(currentFile))}");

        var hasFile = currentFile is not null;
        if (save && hasFile)
        {
            var saveRet = saveFile(currentFile!);
            if (saveRet != 0)
            {
                return Result.Fail<CloseModelData>(
                    $"SaveFile failed (ret={saveRet}); model remains open");
            }
        }

        var initRet = initializeNewModel(eUnits.kip_ft_F);
        if (initRet != 0)
        {
            return Result.Fail<CloseModelData>($"InitializeNewModel failed (ret={initRet})");
        }

        return Result.Ok(new CloseModelData
        {
            ClosedFilePath = currentFile,
            WasSaved = save && hasFile
        });
    }
}
