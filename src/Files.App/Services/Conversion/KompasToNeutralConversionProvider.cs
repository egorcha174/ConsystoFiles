// Copyright (c) Consysto
// Licensed under the MIT License.

using Microsoft.Win32;
using System.IO;
using System.Text;

namespace Files.App.Services.Conversion;

internal enum KompasNeutralFormat
{
    Step,
    Iges,
}

internal sealed class KompasToNeutralConversionProvider(KompasNeutralFormat format) : IFileConversionProvider
{
    private const string KompasProgId = "KOMPAS.Application.7";
    private const int StepCommand = 3;
    private const int IgesCommand = 4;

    private string OutputExtension => format == KompasNeutralFormat.Step ? ".step" : ".igs";
    private string FormatName => format == KompasNeutralFormat.Step ? "STEP" : "IGES";
    private int ConverterCommand => format == KompasNeutralFormat.Step ? StepCommand : IgesCommand;

    public bool IsAvailable
    {
        get
        {
            using var registration = Registry.ClassesRoot.OpenSubKey($@"{KompasProgId}\CLSID");
            return registration?.GetValue(null) is string;
        }
    }

    public bool CanConvert(IReadOnlyList<string> sourcePaths)
    {
        if (sourcePaths.Count == 0)
            return false;

        return sourcePaths.All(path =>
        {
            if (!File.Exists(path))
                return false;

            var extension = Path.GetExtension(path);
            return string.Equals(extension, ".m3d", StringComparison.OrdinalIgnoreCase)
                || string.Equals(extension, ".a3d", StringComparison.OrdinalIgnoreCase);
        });
    }

    public string DisplayName => $"КОМПАС-3D → {FormatName} ({OutputExtension})";

    public async Task<IReadOnlyList<FileConversionResult>> ConvertAsync(
        IReadOnlyList<string> sourcePaths,
        CancellationToken cancellationToken = default)
    {
        var results = new List<FileConversionResult>(sourcePaths.Count);
        foreach (var sourcePath in sourcePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? outputPath = null;
            try
            {
                outputPath = GetAvailableOutputPath(sourcePath);
                await ConvertFileAsync(sourcePath, outputPath, cancellationToken);
                if (!File.Exists(outputPath) || new FileInfo(outputPath).Length == 0)
                    throw new InvalidOperationException($"КОМПАС-3D не создал корректный файл {FormatName}.");
                ValidateOutput(outputPath);

                results.Add(new FileConversionResult(sourcePath, outputPath, null));
            }
            catch (Exception error)
            {
                if (outputPath is not null)
                {
                    try { File.Delete(outputPath); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                results.Add(new FileConversionResult(sourcePath, null, error.Message));
            }
        }

        return results;
    }

    private string GetAvailableOutputPath(string sourcePath)
    {
        var candidate = Path.ChangeExtension(sourcePath, OutputExtension);
        if (!File.Exists(candidate))
            return candidate;

        var directory = Path.GetDirectoryName(sourcePath)!;
        var name = Path.GetFileNameWithoutExtension(sourcePath);
        for (var index = 1; ; index++)
        {
            candidate = Path.Combine(directory, $"{name} ({index}){OutputExtension}");
            if (!File.Exists(candidate))
                return candidate;
        }
    }

    private void ValidateOutput(string outputPath)
    {
        if (format == KompasNeutralFormat.Step)
        {
            var content = File.ReadAllText(outputPath);
            if (!content.StartsWith("ISO-10303-21;", StringComparison.Ordinal)
                || !content.Contains("DATA;", StringComparison.Ordinal)
                || !content.Contains("END-ISO-10303-21;", StringComparison.Ordinal)
                || !content.Contains("SI_UNIT(.MILLI.,.METRE.)", StringComparison.OrdinalIgnoreCase)
                || !content.Contains("CARTESIAN_POINT", StringComparison.Ordinal)
                || !(content.Contains("MANIFOLD_SOLID_BREP", StringComparison.Ordinal)
                    || content.Contains("ADVANCED_FACE", StringComparison.Ordinal)))
                throw new InvalidOperationException("The STEP export is missing valid millimetre units or solid geometry.");
            return;
        }

        if (new FileInfo(outputPath).Length < 160)
            throw new InvalidOperationException("The IGES export is too short to contain a valid model.");

        var hasGlobalSection = false;
        var hasDirectorySection = false;
        var hasTerminateSection = false;
        var hasGeometry = false;
        var geometryTypes = new HashSet<int> { 100, 102, 104, 106, 108, 110, 112, 114, 116, 118, 120, 122, 124, 126, 128, 140, 141, 142, 143, 144, 150, 152, 154, 156, 158, 160, 162, 164, 168, 180, 182, 184, 186, 190, 192, 194, 196, 198, 202, 204, 206, 208, 210, 212, 214, 216, 218, 220, 222, 228, 230, 232, 234, 236, 238, 240, 242, 244, 246, 248, 250, 252, 254, 256 };
        foreach (var line in File.ReadLines(outputPath))
        {
            if (line.Length != 80)
                throw new InvalidOperationException("The IGES export contains a record that is not exactly 80 characters long.");

            var section = line[72];
            hasGlobalSection |= section == 'G';
            hasDirectorySection |= section == 'D';
            hasTerminateSection |= section == 'T';
            if (section == 'D'
                && int.TryParse(line[..8].Trim(), out var entityType)
                && geometryTypes.Contains(entityType))
                hasGeometry = true;
        }

        if (!hasGlobalSection || !hasDirectorySection || !hasTerminateSection || !hasGeometry)
            throw new InvalidOperationException("The IGES export is missing its global, directory, terminate, or geometry records.");
    }

    private Task ConvertFileAsync(string sourcePath, string outputPath, CancellationToken cancellationToken)
    {
        var markerPath = Path.Combine(Path.GetTempPath(), $"ConsystoKompas-{Guid.NewGuid():N}.pid");
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            $sourcePath = '{{EscapePowerShellString(sourcePath)}}'
            $outputPath = '{{EscapePowerShellString(outputPath)}}'
            $markerPath = '{{EscapePowerShellString(markerPath)}}'
            $command = {{ConverterCommand}}
            $kompas = $null
            $document = $null
            $processId = 0
            $processStartTicks = 0L
            $ownsKompas = $false

            try {
                $existingProcessIds = @(Get-Process -Name KOMPAS -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Id)

                $kompasType = [Type]::GetTypeFromProgID('{{KompasProgId}}')
                if ($null -eq $kompasType) {
                    throw 'Регистрация COM КОМПАС-3D не найдена.'
                }
                $kompas = [Activator]::CreateInstance($kompasType)
                if ($null -eq $kompas) {
                    throw 'Не удалось запустить изолированный экземпляр КОМПАС-3D.'
                }

                $ownedProcess = $null
                for ($attempt = 0; $attempt -lt 40 -and $ownedProcess -eq $null; $attempt++) {
                    $newProcesses = @(Get-Process -Name KOMPAS -ErrorAction SilentlyContinue | Where-Object { $existingProcessIds -notcontains $_.Id })
                    if ($newProcesses.Count -eq 1) {
                        $ownedProcess = $newProcesses[0]
                    }
                    elseif ($newProcesses.Count -gt 1) {
                        throw 'Не удалось однозначно определить изолированный процесс КОМПАС-3D.'
                    }
                    else {
                        Start-Sleep -Milliseconds 500
                    }
                }
                if ($ownedProcess -eq $null) {
                    if ($existingProcessIds.Count -gt 0) { throw 'Не удалось создать отдельный экземпляр КОМПАС-3D. Пользовательская сессия оставлена без изменений.' }
                    throw 'Не удалось определить процесс запущенного КОМПАС-3D.'
                }

                $processId = [int]$ownedProcess.Id
                $processStartTicks = [long]$ownedProcess.StartTime.ToUniversalTime().Ticks
                $ownsKompas = $true
                [IO.File]::WriteAllText($markerPath, "PID|$processId|$processStartTicks")
                $ownedProcess.Dispose()
                $kompas.Visible = $false

                $document = $kompas.Documents.Open($sourcePath, $true, $false)
                if ($null -eq $document) {
                    throw 'КОМПАС-3D не смог открыть исходный файл.'
                }

                $converted = $document.SaveAsEx($outputPath, $command)
                if (-not [bool]$converted) {
                    throw "КОМПАС-3D вернул отказ при экспорте {{FormatName}}."
                }
            }
            finally {
                if ($document -ne $null) {
                    try { $document.Close(0) } catch { }
                    if ([Runtime.InteropServices.Marshal]::IsComObject($document)) {
                        try { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($document) } catch { }
                    }
                }
                if ($kompas -ne $null) {
                    if ($ownsKompas) {
                        try { $kompas.Quit() } catch { }
                    }
                    if ([Runtime.InteropServices.Marshal]::IsComObject($kompas)) {
                        try { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($kompas) } catch { }
                    }
                }
                [GC]::Collect()
                [GC]::WaitForPendingFinalizers()

                if ($ownsKompas -and $processId -gt 0) {
                    $ownedProcess = Get-Process -Id $processId -ErrorAction SilentlyContinue
                    if ($ownedProcess -ne $null) {
                        if ($ownedProcess.StartTime.ToUniversalTime().Ticks -eq $processStartTicks) {
                            try { [void]$ownedProcess.WaitForExit(20000) } catch { }
                            if (-not $ownedProcess.HasExited) {
                                try { $ownedProcess.Kill(); [void]$ownedProcess.WaitForExit(5000) } catch { }
                            }
                            $stillRunning = -not $ownedProcess.HasExited
                            $ownedProcess.Dispose()
                            if ($stillRunning) {
                                throw 'Изолированный процесс КОМПАС-3D не завершился после конвертации.'
                            }
                        }
                        else {
                            $ownedProcess.Dispose()
                            throw 'Идентификатор процесса КОМПАС-3D изменился; процесс оставлен без вмешательства.'
                        }
                    }
                }
            }
            """;

        return PowerShellComRunner.RunAsync(
            script,
            $"КОМПАС-3D не завершил экспорт {FormatName} за пять минут.",
            cancellationToken,
            markerPath,
            "KOMPAS");
    }

    private static string EscapePowerShellString(string value)
        => value.Replace("'", "''", StringComparison.Ordinal);
}




