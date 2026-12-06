// Copyright (c) Consysto
// Licensed under the MIT License.

using Microsoft.Win32;
using System.IO;

namespace Files.App.Services.Conversion;

internal sealed class WordToPdfConversionProvider : IFileConversionProvider
{
    private static readonly HashSet<string> supportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".doc", ".docx", ".rtf"
    };

    public bool IsAvailable
    {
        get
        {
            using var registration = Registry.ClassesRoot.OpenSubKey(@"Word.Application\CLSID");
            return registration?.GetValue(null) is string;
        }
    }

    public bool CanConvert(IReadOnlyList<string> sourcePaths)
        => sourcePaths.Count > 0 && sourcePaths.All(path =>
            File.Exists(path) && supportedExtensions.Contains(Path.GetExtension(path)));

    public string DisplayName => "PDF (.pdf)";

    public async Task<IReadOnlyList<FileConversionResult>> ConvertAsync(IReadOnlyList<string> sourcePaths, CancellationToken cancellationToken = default)
    {
        var results = new List<FileConversionResult>(sourcePaths.Count);
        foreach (var sourcePath in sourcePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var outputPath = GetAvailableOutputPath(sourcePath);
                await ConvertFileAsync(sourcePath, outputPath, cancellationToken);
                if (!File.Exists(outputPath) || new FileInfo(outputPath).Length == 0)
                    throw new InvalidOperationException("Microsoft Word did not create a valid PDF file.");

                results.Add(new FileConversionResult(sourcePath, outputPath, null));
            }
            catch (Exception error)
            {
                results.Add(new FileConversionResult(sourcePath, null, error.Message));
            }
        }

        return results;
    }

    private static string GetAvailableOutputPath(string sourcePath)
    {
        var candidate = Path.ChangeExtension(sourcePath, ".pdf");
        if (!File.Exists(candidate))
            return candidate;

        var directory = Path.GetDirectoryName(sourcePath)!;
        var name = Path.GetFileNameWithoutExtension(sourcePath);
        for (var index = 1; ; index++)
        {
            candidate = Path.Combine(directory, $"{name} ({index}).pdf");
            if (!File.Exists(candidate))
                return candidate;
        }
    }

    private static Task ConvertFileAsync(string sourcePath, string outputPath, CancellationToken cancellationToken)
    {
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            $sourcePath = '{{EscapePowerShellString(sourcePath)}}'
            $outputPath = '{{EscapePowerShellString(outputPath)}}'
            $word = $null
            $document = $null
            $ownsWord = $false
            try {
                $existingWordProcessIds = @(Get-Process -Name WINWORD -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Id)
                $word = New-Object -ComObject Word.Application
                $wordProcessId = (Get-Process -Name WINWORD -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -eq [IntPtr]$word.Hwnd } | Select-Object -First 1 -ExpandProperty Id)
                if ($null -eq $wordProcessId -or $existingWordProcessIds -contains [int]$wordProcessId) {
                    [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($word)
                    $word = $null
                    throw 'Word automation did not create an isolated process. Close Word and retry to protect the open user session.'
                }
                $ownsWord = $true
                $word.Visible = $false
                $word.DisplayAlerts = 0
                $document = $word.Documents.Open($sourcePath, $false, $true)
                $document.ExportAsFixedFormat($outputPath, 17)
                $document.Close(0)
                $document = $null
            }
            finally {
                if ($document -ne $null) {
                    $document.Close(0)
                    [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($document)
                }
                if ($word -ne $null) {
                    if ($ownsWord) {
                        $word.Quit()
                    }
                    [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($word)
                }
                [GC]::Collect()
                [GC]::WaitForPendingFinalizers()
            }
            """;

        return PowerShellComRunner.RunAsync(script, "Word did not finish the PDF export within five minutes.", cancellationToken);
    }

    private static string EscapePowerShellString(string value) => value.Replace("'", "''", StringComparison.Ordinal);
}
