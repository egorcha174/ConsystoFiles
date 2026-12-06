// Copyright (c) Consysto
// Licensed under the MIT License.

using Microsoft.Win32;
using System.IO;
using System.IO.Compression;
using System.Text.Json;

namespace Files.App.Services.Conversion;

internal enum NeutralCadSourceFamily { Inventor, SolidWorks }
internal enum InventorNeutralFormat
{
    Step,
    Iges,
    Stl,
    Obj,
    Glb,
    Usdz,
}

internal sealed class InventorToNeutralConversionProvider(InventorNeutralFormat format, NeutralCadSourceFamily sourceFamily = NeutralCadSourceFamily.Inventor) : IFileConversionProvider
{
    private const string InventorProgId = "Inventor.Application";
    private const string StepTranslatorId = "{90AF7F40-0C01-11D5-8E83-0010B541CD80}";
    private const string IgesTranslatorId = "{90AF7F44-0C01-11D5-8E83-0010B541CD80}";
    private const string StlTranslatorId = "{533E9A98-FC3B-11D4-8E7E-0010B541CD80}";
    private const string ObjTranslatorId = "{f539fb09-fc01-4260-a429-1818b14d6bac}";
    private const string GlbTranslatorId = "{856E3C5D-A1F4-4B86-A6C0-8B849C0C8BE0}";
    private const string UsdzTranslatorId = "{2F08D88C-E86A-490E-9059-DD97A44020AC}";
    private const string SolidWorksTranslatorId = "{402BE503-725D-41CB-B746-D557AB83BAF1}";
    private const string SolidWorksTranslatorManifest = "autodesk.translatorsw.inventor.addin";
    private const int FileBrowseIoMechanism = 13059;

    private string OutputExtension => format switch { InventorNeutralFormat.Step => ".step", InventorNeutralFormat.Iges => ".igs", InventorNeutralFormat.Stl => ".stl", InventorNeutralFormat.Obj => ".obj", InventorNeutralFormat.Glb => ".glb", InventorNeutralFormat.Usdz => ".usdz", _ => throw new ArgumentOutOfRangeException(nameof(format)) };
    private string TranslatorId => format switch { InventorNeutralFormat.Step => StepTranslatorId, InventorNeutralFormat.Iges => IgesTranslatorId, InventorNeutralFormat.Stl => StlTranslatorId, InventorNeutralFormat.Obj => ObjTranslatorId, InventorNeutralFormat.Glb => GlbTranslatorId, InventorNeutralFormat.Usdz => UsdzTranslatorId, _ => throw new ArgumentOutOfRangeException(nameof(format)) };
    private string TranslatorManifest => format switch { InventorNeutralFormat.Step => "autodesk.translatorstep.inventor.addin", InventorNeutralFormat.Iges => "autodesk.translatoriges.inventor.addin", InventorNeutralFormat.Stl => "autodesk.translatorstlexport.inventor.addin", InventorNeutralFormat.Obj => "autodesk.translatorobjexport.inventor.addin", InventorNeutralFormat.Glb => "Autodesk.TranslatorglTFExport.Inventor.addin", InventorNeutralFormat.Usdz => "Autodesk.TranslatorUSDzExport.Inventor.addin", _ => throw new ArgumentOutOfRangeException(nameof(format)) };
    private string SourceFamily => sourceFamily.ToString();
    private string FormatName => format switch { InventorNeutralFormat.Step => "STEP", InventorNeutralFormat.Iges => "IGES", InventorNeutralFormat.Stl => "STL", InventorNeutralFormat.Obj => "OBJ", InventorNeutralFormat.Glb => "glTF (GLB)", InventorNeutralFormat.Usdz => "USDZ", _ => throw new ArgumentOutOfRangeException(nameof(format)) };


    public bool IsAvailable
    {
        get
        {
            // A running user session is allowed. Conversion creates a separate COM
            // instance and verifies its process ID before changing any application state.

            using var registration = Registry.ClassesRoot.OpenSubKey($@"{InventorProgId}\CLSID");
            if (registration?.GetValue(null) is not string)
                return false;

            using var currentVersion = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Autodesk\Inventor\Current Version");
            var executable = currentVersion?.GetValue("Executable") as string;
            if (string.IsNullOrWhiteSpace(executable))
                return false;

            var manifestPath = Path.Combine(
                Path.GetDirectoryName(executable)!, "Addins", TranslatorManifest);
            return File.Exists(manifestPath)
                && (sourceFamily != NeutralCadSourceFamily.SolidWorks
                    || File.Exists(Path.Combine(Path.GetDirectoryName(executable)!, "Addins", SolidWorksTranslatorManifest)));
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
            return sourceFamily switch
            {
                NeutralCadSourceFamily.Inventor =>
                    string.Equals(extension, ".ipt", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(extension, ".iam", StringComparison.OrdinalIgnoreCase),
                NeutralCadSourceFamily.SolidWorks =>
                    (format is InventorNeutralFormat.Step or InventorNeutralFormat.Iges)
                    && (string.Equals(extension, ".sldprt", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(extension, ".sldasm", StringComparison.OrdinalIgnoreCase)),
                _ => false,
            };
        });
    }

    public string DisplayName => sourceFamily == NeutralCadSourceFamily.SolidWorks
        ? $"SolidWorks в†’ {FormatName} ({OutputExtension})"
        : $"{FormatName} ({OutputExtension})";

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
                    throw new InvalidOperationException($"Inventor did not create a valid {FormatName} file.");
                ValidateOutput(outputPath);

                results.Add(new FileConversionResult(sourcePath, outputPath, null));
            }
            catch (Exception error)
            {
                if (outputPath is not null)
                    DeletePartialOutput(outputPath);
                results.Add(new FileConversionResult(sourcePath, null, error.Message));
            }
        }

        return results;
    }

    private string GetAvailableOutputPath(string sourcePath)
    {
        var candidate = Path.ChangeExtension(sourcePath, OutputExtension);
        if (!HasOutputCollision(candidate))
            return candidate;

        var directory = Path.GetDirectoryName(sourcePath)!;
        var name = Path.GetFileNameWithoutExtension(sourcePath);
        for (var index = 1; ; index++)
        {
            candidate = Path.Combine(directory, $"{name} ({index}){OutputExtension}");
            if (!HasOutputCollision(candidate))
                return candidate;
        }
    }

    private bool HasOutputCollision(string outputPath)
    {
        if (File.Exists(outputPath))
            return true;

        return format == InventorNeutralFormat.Obj
            && File.Exists(Path.ChangeExtension(outputPath, ".mtl"));
    }

    private void ValidateOutput(string outputPath)
    {
        if (format == InventorNeutralFormat.Stl)
        {
            using var stream = File.OpenRead(outputPath);
            if (stream.Length < 84)
                throw new InvalidOperationException("STL export is shorter than its binary header.");

            var header = new byte[84];
            stream.ReadExactly(header);
            var triangleCount = BitConverter.ToUInt32(header, 80);
            var expectedLength = 84L + (50L * triangleCount);
            if (triangleCount == 0 || stream.Length != expectedLength)
                throw new InvalidOperationException("STL export has an invalid triangle count or binary length.");
            return;
        }

        if (format == InventorNeutralFormat.Glb)
        {
            ValidateGlb(outputPath);
            return;
        }

        if (format == InventorNeutralFormat.Usdz)
        {
            ValidateUsdz(outputPath);
            return;
        }

        if (format != InventorNeutralFormat.Obj)
            return;

        var outputDirectory = Path.GetDirectoryName(outputPath)!;
        var fullOutputDirectory = Path.GetFullPath(outputDirectory);
        var directoryPrefix = Path.EndsInDirectorySeparator(fullOutputDirectory)
            ? fullOutputDirectory
            : fullOutputDirectory + Path.DirectorySeparatorChar;
        var vertexCount = 0;
        var faceCount = 0;
        var materialLibraryCount = 0;
        foreach (var line in File.ReadLines(outputPath))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("v ", StringComparison.Ordinal))
            {
                var coordinates = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (coordinates.Length < 4
                    || !double.TryParse(coordinates[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var x)
                    || !double.TryParse(coordinates[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var y)
                    || !double.TryParse(coordinates[3], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var z)
                    || !double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z))
                    throw new InvalidOperationException("OBJ export contains an invalid vertex.");
                vertexCount++;
                continue;
            }

            if (trimmed.StartsWith("f ", StringComparison.Ordinal))
            {
                var indices = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (indices.Length < 4)
                    throw new InvalidOperationException("OBJ export contains a face with fewer than three vertices.");
                faceCount++;
                continue;
            }

            if (!trimmed.StartsWith("mtllib ", StringComparison.OrdinalIgnoreCase))
                continue;

            var materialFile = trimmed[7..].Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(materialFile))
                throw new InvalidOperationException("OBJ export contains an empty material library reference.");

            var materialPath = Path.GetFullPath(Path.Combine(outputDirectory, materialFile));
            if (!materialPath.StartsWith(directoryPrefix, StringComparison.OrdinalIgnoreCase)
                || !File.Exists(materialPath)
                || new FileInfo(materialPath).Length == 0)
                throw new InvalidOperationException($"OBJ material library is missing, empty, or points outside the output folder: {materialFile}");
            materialLibraryCount++;
        }

        if (vertexCount == 0 || faceCount == 0 || materialLibraryCount == 0)
            throw new InvalidOperationException("OBJ export does not contain usable geometry and a material library.");
    }

    private static void ValidateGlb(string outputPath)
    {
        using var stream = File.OpenRead(outputPath);
        if (stream.Length < 20)
            throw new InvalidOperationException("GLB export is shorter than its binary header.");

        using var reader = new BinaryReader(stream);
        if (reader.ReadUInt32() != 0x46546C67 || reader.ReadUInt32() != 2)
            throw new InvalidOperationException("GLB export does not have a valid glTF 2.0 header.");

        var declaredLength = reader.ReadUInt32();
        if (declaredLength != stream.Length)
            throw new InvalidOperationException("GLB export length does not match its header.");

        JsonDocument? jsonDocument = null;
        var hasBinaryChunk = false;
        try
        {
            while (stream.Position < stream.Length)
            {
                if (stream.Length - stream.Position < 8)
                    throw new InvalidOperationException("GLB export contains a truncated chunk header.");

                var chunkLength = reader.ReadUInt32();
                var chunkType = reader.ReadUInt32();
                if (chunkLength > stream.Length - stream.Position)
                    throw new InvalidOperationException("GLB export contains a chunk that exceeds the file length.");

                if (chunkType == 0x4E4F534A)
                {
                    if (jsonDocument is not null || stream.Position != 20)
                        throw new InvalidOperationException("GLB export contains an unexpected JSON chunk.");

                    var jsonBytes = reader.ReadBytes(checked((int)chunkLength));
                    var jsonLength = jsonBytes.Length;
                    while (jsonLength > 0 && (jsonBytes[jsonLength - 1] == 0 || jsonBytes[jsonLength - 1] == 0x20))
                        jsonLength--;
                    jsonDocument = JsonDocument.Parse(jsonBytes.AsMemory(0, jsonLength));
                    continue;
                }

                if (chunkType == 0x004E4942)
                {
                    hasBinaryChunk = true;
                    stream.Seek(chunkLength, SeekOrigin.Current);
                    continue;
                }

                throw new InvalidOperationException("GLB export contains an unsupported chunk type.");
            }

            if (jsonDocument is null || !hasBinaryChunk)
                throw new InvalidOperationException("GLB export is missing its JSON or binary geometry chunk.");

            var root = jsonDocument.RootElement;
            if (!root.TryGetProperty("asset", out var asset)
                || !asset.TryGetProperty("version", out var version)
                || version.GetString() != "2.0")
                throw new InvalidOperationException("GLB export does not declare glTF version 2.0.");

            if (!root.TryGetProperty("buffers", out var buffers) || buffers.GetArrayLength() == 0
                || !root.TryGetProperty("nodes", out var nodes) || nodes.GetArrayLength() == 0
                || !root.TryGetProperty("meshes", out var meshes) || meshes.GetArrayLength() == 0
                || !root.TryGetProperty("materials", out var materials) || materials.GetArrayLength() == 0)
                throw new InvalidOperationException("GLB export is missing geometry, buffers, nodes, or material definitions.");

            if (!root.TryGetProperty("accessors", out var accessors))
                throw new InvalidOperationException("GLB export is missing geometry accessors.");

            var primitiveCount = 0;
            foreach (var mesh in meshes.EnumerateArray())
            {
                if (!mesh.TryGetProperty("primitives", out var primitives))
                    throw new InvalidOperationException("GLB export contains a mesh without primitives.");

                foreach (var primitive in primitives.EnumerateArray())
                {
                    if (!primitive.TryGetProperty("attributes", out var attributes)
                        || !attributes.TryGetProperty("POSITION", out var position)
                        || position.ValueKind != JsonValueKind.Number
                        || !position.TryGetInt32(out var accessorIndex)
                        || accessorIndex < 0 || accessorIndex >= accessors.GetArrayLength())
                        throw new InvalidOperationException("GLB export contains a primitive without a valid position accessor.");

                    var accessor = accessors[accessorIndex];
                    if (!accessor.TryGetProperty("min", out var minimum)
                        || !accessor.TryGetProperty("max", out var maximum)
                        || minimum.GetArrayLength() != 3 || maximum.GetArrayLength() != 3)
                        throw new InvalidOperationException("GLB export contains invalid position bounds.");

                    for (var axis = 0; axis < 3; axis++)
                    {
                        if (!minimum[axis].TryGetDouble(out var minValue)
                            || !maximum[axis].TryGetDouble(out var maxValue)
                            || !double.IsFinite(minValue) || !double.IsFinite(maxValue)
                            || minValue > maxValue)
                            throw new InvalidOperationException("GLB export contains non-finite or inverted position bounds.");
                    }

                    primitiveCount++;
                }
            }

            if (primitiveCount == 0)
                throw new InvalidOperationException("GLB export does not contain any renderable geometry.");
        }
        catch (JsonException error)
        {
            throw new InvalidOperationException("GLB export contains invalid JSON metadata.", error);
        }
        finally
        {
            jsonDocument?.Dispose();
        }
    }

    private static void ValidateUsdz(string outputPath)
    {
        try
        {
            using var archive = ZipFile.OpenRead(outputPath);
            if (archive.Entries.Count == 0)
                throw new InvalidOperationException("USDZ export is an empty package.");

            var stage = archive.Entries[0];
            var stageExtension = Path.GetExtension(stage.FullName);
            if (stage.Length < 8
                || !(stageExtension.Equals(".usdc", StringComparison.OrdinalIgnoreCase)
                    || stageExtension.Equals(".usd", StringComparison.OrdinalIgnoreCase)
                    || stageExtension.Equals(".usda", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("USDZ package does not start with a USD stage file.");

            foreach (var entry in archive.Entries)
            {
                var normalizedName = entry.FullName.Replace('\\', '/');
                if (entry.Length <= 0 || entry.CompressedLength != entry.Length
                    || normalizedName.StartsWith("/", StringComparison.Ordinal)
                    || normalizedName.Split('/').Any(segment => segment is ".." or "."))
                    throw new InvalidOperationException("USDZ package contains an empty, compressed, or unsafe asset entry.");
            }

            using var stageStream = stage.Open();
            Span<byte> signature = stackalloc byte[8];
            var bytesRead = stageStream.Read(signature);
            var isBinaryUsd = bytesRead == 8 && signature.SequenceEqual("PXR-USDC"u8);
            var isAsciiUsd = bytesRead >= 7 && signature[..7].SequenceEqual("#usda 1"u8);
            if (!isBinaryUsd && !isAsciiUsd)
                throw new InvalidOperationException("USDZ package contains an invalid USD stage signature.");
        }
        catch (InvalidDataException error)
        {
            throw new InvalidOperationException("USDZ export is not a valid ZIP-based USD package.", error);
        }
    }

    private void DeletePartialOutput(string outputPath)
    {
        try { File.Delete(outputPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        if (format == InventorNeutralFormat.Obj)
        {
            var materialPath = Path.ChangeExtension(outputPath, ".mtl");
            try { File.Delete(materialPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
    private Task ConvertFileAsync(string sourcePath, string outputPath, CancellationToken cancellationToken)
    {
        var ownedProcessMarkerPath = Path.Combine(Path.GetTempPath(), $"ConsystoInventor-{Guid.NewGuid():N}.pid");

        var script = $$"""
            $ErrorActionPreference = 'Stop'
            $sourcePath = '{{EscapePowerShellString(sourcePath)}}'
            $outputPath = '{{EscapePowerShellString(outputPath)}}'
            $ownedProcessMarkerPath = '{{EscapePowerShellString(ownedProcessMarkerPath)}}'
            $translatorId = '{{TranslatorId}}'
            $sourceFamily = '{{SourceFamily}}'
            $inventor = $null
            $document = $null
            $translator = $null
            $transientObjects = $null
            $context = $null
            $options = $null
            $dataMedium = $null
            $inventorProcessId = 0
            $ownsInventor = $false
            $temporaryOutputPath = $null

            try {
            Add-Type -TypeDefinition 'using System; using System.Runtime.InteropServices; public static class ConsystoInventorAutomation { [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr windowHandle, out uint processId); public static uint GetProcessId(IntPtr windowHandle) { uint processId; GetWindowThreadProcessId(windowHandle, out processId); return processId; } }'

            function Test-ConsystoSourceOpenInApplication {
                param([object]$Application, [string]$SourcePath)

                $documents = $null
                try {
                    $documents = $Application.Documents
                    for ($documentIndex = 1; $documentIndex -le [int]$documents.Count; $documentIndex++) {
                        $document = $null
                        try {
                            $document = $documents.Item($documentIndex)
                            $documentPath = [string]$document.FullFileName
                            if (-not [string]::IsNullOrWhiteSpace($documentPath) -and
                                [string]::Equals(
                                    [IO.Path]::GetFullPath($documentPath),
                                    [IO.Path]::GetFullPath($SourcePath),
                                    [StringComparison]::OrdinalIgnoreCase)) {
                                return $true
                            }
                        }
                        finally {
                            if ($document -ne $null -and [Runtime.InteropServices.Marshal]::IsComObject($document)) {
                                [void][Runtime.InteropServices.Marshal]::ReleaseComObject($document)
                            }
                        }
                    }
                    return $false
                }
                finally {
                    if ($documents -ne $null -and [Runtime.InteropServices.Marshal]::IsComObject($documents)) {
                        [void][Runtime.InteropServices.Marshal]::ReleaseComObject($documents)
                    }
                }
            }

            $existingProcessIds = @(Get-Process -Name Inventor -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Id)
            $activeInventor = $null
            try {
                $activeInventor = [Runtime.InteropServices.Marshal]::GetActiveObject('{{InventorProgId}}')
            }
            catch {
                if ($existingProcessIds.Count -gt 0) {
                    throw 'Inventor is running, but its active COM session could not be inspected safely. Conversion was cancelled.'
                }
            }

            if ($activeInventor -ne $null) {
                $activeInventorProcessId = [int][ConsystoInventorAutomation]::GetProcessId([IntPtr]$activeInventor.MainFrameHWND)
                if ($activeInventorProcessId -eq 0 -or $existingProcessIds -notcontains $activeInventorProcessId) {
                    throw 'Could not identify the active Inventor session safely.'
                }
                if ($existingProcessIds.Count -gt 1) {
                    throw 'Multiple Inventor sessions are running. Close the other sessions before converting to ensure the source is not open.'
                }
                if (Test-ConsystoSourceOpenInApplication -Application $activeInventor -SourcePath $sourcePath) {
                    throw 'The source document is already open in your Inventor session. Close that document before converting it.'
                }
            }

            $inventorType = [Type]::GetTypeFromProgID('{{InventorProgId}}')
            if ($null -eq $inventorType) {
                throw 'Autodesk Inventor COM registration was not found.'
            }
            $inventor = [Activator]::CreateInstance($inventorType)
            if ($null -eq $inventor) {
                throw 'Could not create an Autodesk Inventor automation instance.'
            }

            [uint32]$inventorProcessId = [ConsystoInventorAutomation]::GetProcessId([IntPtr]$inventor.MainFrameHWND)
            if ($inventorProcessId -eq 0) {
                throw 'Could not identify the Inventor automation process safely.'
            }
            if ($existingProcessIds -contains [int]$inventorProcessId) {
                throw 'Inventor automation returned an existing user session. No changes were made to it.'
            }
            $ownsInventor = $true
            $ownedProcess = Get-Process -Id $inventorProcessId -ErrorAction Stop
            [IO.File]::WriteAllText($ownedProcessMarkerPath, "PID|$inventorProcessId|$($ownedProcess.StartTime.ToUniversalTime().Ticks)")
            $ownedProcess.Dispose()
            $inventor.Visible = $false
            $inventor.SilentOperation = $true

            if ($activeInventor -ne $null -and
                (Test-ConsystoSourceOpenInApplication -Application $activeInventor -SourcePath $sourcePath)) {
                throw 'The source document was opened in your Inventor session during startup. Conversion was cancelled.'
            }
                if ($sourceFamily -eq 'SolidWorks') {
                    $sourceTranslator = $inventor.ApplicationAddIns.ItemById('{{SolidWorksTranslatorId}}')
                    if ($null -eq $sourceTranslator) {
                        throw 'The Inventor SolidWorks import translator is not installed.'
                    }
                    if (-not $sourceTranslator.Activated) {
                        $sourceTranslator.Activate()
                    }
                    [void][Runtime.InteropServices.Marshal]::ReleaseComObject($sourceTranslator)
                    $sourceTranslator = $null
                }
                $document = $inventor.Documents.Open($sourcePath, $false)
                if ($null -eq $document) {
                    throw 'Inventor could not open the source document.'
                }
                $translator = $inventor.ApplicationAddIns.ItemById($translatorId)
                if ($null -eq $translator) {
                    throw 'The required Inventor translator is not installed.'
                }
                if (-not $translator.Activated) {
                    $translator.Activate()
                }

                $transientObjects = $inventor.TransientObjects
                $context = $transientObjects.CreateTranslationContext()
                $context.Type = {{FileBrowseIoMechanism}}
                $options = $transientObjects.CreateNameValueMap()
                [void]$translator.HasSaveCopyAsOptions($document, $context, $options)
                if ('{{FormatName}}' -eq 'STL') {
                    $options.Value('OutputFileType') = 0
                    $options.Value('ExportUnits') = 5
                    $options.Value('ExportFileStructure') = 0
                    $options.Value('Resolution') = 1
                    $options.Value('ExportColor') = $true
                }
                elseif ('{{FormatName}}' -eq 'OBJ') {
                    $options.Value('ExportUnits') = 5
                    $options.Value('ExportFileStructure') = 0
                    $options.Value('Resolution') = 1
                }

                $dataMedium = $transientObjects.CreateDataMedium()
                if ('{{FormatName}}' -eq 'USDZ') {
                    $temporaryOutputPath = Join-Path ([IO.Path]::GetDirectoryName($outputPath)) ("Consysto_USDZ_" + [Guid]::NewGuid().ToString('N') + ".usdz")
                    $dataMedium.FileName = $temporaryOutputPath
                }
                else {
                    $dataMedium.FileName = $outputPath
                }
                $translator.SaveCopyAs($document, $context, $options, $dataMedium)
                if ('{{FormatName}}' -eq 'USDZ') {
                    if (-not (Test-Path -LiteralPath $temporaryOutputPath)) {
                        throw 'Inventor did not create the temporary USDZ package.'
                    }
                    Move-Item -LiteralPath $temporaryOutputPath -Destination $outputPath
                }
            }
            finally {
                if ($document -ne $null) {
                    try { $document.Close($false) } catch { }
                    try { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($document) } catch { }
                }
                if (-not [string]::IsNullOrWhiteSpace($temporaryOutputPath)) {
                    try { Remove-Item -LiteralPath $temporaryOutputPath -Force -ErrorAction SilentlyContinue } catch { }
                }
                if ($dataMedium -ne $null) {
                    try { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($dataMedium) } catch { }
                }
                if ($options -ne $null) {
                    try { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($options) } catch { }
                }
                if ($context -ne $null) {
                    try { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($context) } catch { }
                }
                if ($translator -ne $null) {
                    try { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($translator) } catch { }
                }
                if ($transientObjects -ne $null) {
                    try { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($transientObjects) } catch { }
                }
                if ($activeInventor -ne $null) {
                    try { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($activeInventor) } catch { }
                }
                if ($inventor -ne $null) {
                    if ($ownsInventor) {
                        try { $inventor.Quit() } catch { }
                    }
                    try { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($inventor) } catch { }
                }
                [GC]::Collect()
                [GC]::WaitForPendingFinalizers()

                if ($ownsInventor -and $inventorProcessId -gt 0) {
                    $ownedProcess = Get-Process -Id $inventorProcessId -ErrorAction SilentlyContinue
                    if ($ownedProcess -ne $null) {
                        try { [void]$ownedProcess.WaitForExit(20000) } catch { }
                        if (-not $ownedProcess.HasExited) {
                            try { $ownedProcess.Kill(); [void]$ownedProcess.WaitForExit(5000) } catch { }
                        }
                        $stillRunning = -not $ownedProcess.HasExited
                        $ownedProcess.Dispose()
                        if ($stillRunning) {
                            throw 'The isolated Inventor process did not exit after conversion and was stopped.'
                        }
                    }
                }
            }
            """;


        return PowerShellComRunner.RunAsync(
            script,
            $"Autodesk Inventor did not finish the {FormatName} export within five minutes.",
            cancellationToken,
            ownedProcessMarkerPath);
    }

    private static string EscapePowerShellString(string value)
        => value.Replace("'", "''", StringComparison.Ordinal);
}









