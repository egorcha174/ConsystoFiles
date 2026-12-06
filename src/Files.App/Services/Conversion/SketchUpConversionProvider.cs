// Copyright (c) Consysto
// Licensed under the MIT License.

using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Files.App.Services.Conversion;

internal enum SketchUpExportFormat { Collada, Obj, Fbx, ThreeDs, Dwg, Dxf }

internal sealed class SketchUpConversionProvider(SketchUpExportFormat format) : IFileConversionProvider
{
    private static readonly TimeSpan ConversionTimeout = TimeSpan.FromMinutes(5);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr windowHandle, int command);

    private string OutputExtension => format switch
    {
        SketchUpExportFormat.Collada => ".dae", SketchUpExportFormat.Obj => ".obj",
        SketchUpExportFormat.Fbx => ".fbx", SketchUpExportFormat.ThreeDs => ".3ds",
        SketchUpExportFormat.Dwg => ".dwg", SketchUpExportFormat.Dxf => ".dxf",
        _ => throw new ArgumentOutOfRangeException(nameof(format)),
    };

    private string FormatName => format switch
    {
        SketchUpExportFormat.Collada => "COLLADA", SketchUpExportFormat.Obj => "OBJ",
        SketchUpExportFormat.Fbx => "FBX", SketchUpExportFormat.ThreeDs => "3DS",
        SketchUpExportFormat.Dwg => "DWG", SketchUpExportFormat.Dxf => "DXF",
        _ => throw new ArgumentOutOfRangeException(nameof(format)),
    };

    public bool IsAvailable => FindSketchUpExecutable() is not null;
    public string DisplayName => $"SketchUp → {FormatName} ({OutputExtension})";

    public bool CanConvert(IReadOnlyList<string> sourcePaths)
        => sourcePaths.Count > 0 && sourcePaths.All(path => !string.IsNullOrWhiteSpace(path)
            && File.Exists(path) && string.Equals(Path.GetExtension(path), ".skp", StringComparison.OrdinalIgnoreCase));

    public async Task<IReadOnlyList<FileConversionResult>> ConvertAsync(IReadOnlyList<string> sourcePaths, CancellationToken cancellationToken = default)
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
                    throw new InvalidOperationException($"SketchUp did not create a valid {FormatName} file.");
                ValidateOutput(outputPath);
                results.Add(new FileConversionResult(sourcePath, outputPath, null));
            }
            catch (Exception error)
            {
                if (outputPath is not null) DeletePartialOutput(outputPath);
                results.Add(new FileConversionResult(sourcePath, null, error.Message));
            }
        }
        return results;
    }

    private string GetAvailableOutputPath(string sourcePath)
    {
        var candidate = Path.ChangeExtension(sourcePath, OutputExtension);
        if (!HasOutputCollision(candidate)) return candidate;
        var directory = Path.GetDirectoryName(sourcePath)!;
        var name = Path.GetFileNameWithoutExtension(sourcePath);
        for (var index = 1; ; index++)
        {
            candidate = Path.Combine(directory, $"{name} ({index}){OutputExtension}");
            if (!HasOutputCollision(candidate)) return candidate;
        }
    }

    private bool HasOutputCollision(string path)
        => File.Exists(path) || (format == SketchUpExportFormat.Obj && File.Exists(Path.ChangeExtension(path, ".mtl")));

    private void DeletePartialOutput(string path)
    {
        TryDelete(path);
        if (format == SketchUpExportFormat.Obj) TryDelete(Path.ChangeExtension(path, ".mtl"));
    }

    private async Task ConvertFileAsync(string sourcePath, string outputPath, CancellationToken cancellationToken)
    {
        var executable = FindSketchUpExecutable() ?? throw new InvalidOperationException("SketchUp 2022 or newer was not found.");
        var running = Process.GetProcessesByName("SketchUp");
        try
        {
            if (running.Length > 0)
                throw new InvalidOperationException("SketchUp is already running. Close it before conversion so Consysto Files cannot interfere with an open user session.");
        }
        finally { foreach (var item in running) item.Dispose(); }

        var scriptPath = Path.Combine(Path.GetTempPath(), $"Consysto-SketchUp-{Guid.NewGuid():N}.rb");
        var logPath = Path.Combine(Path.GetTempPath(), $"Consysto-SketchUp-{Guid.NewGuid():N}.log");
        var temporaryOutputPath = Path.Combine(Path.GetTempPath(), $"Consysto-SketchUp-{Guid.NewGuid():N}{OutputExtension}");
        try
        {
            await File.WriteAllTextAsync(scriptPath, BuildRubyScript(), new UTF8Encoding(false), cancellationToken);
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = executable, WorkingDirectory = Path.GetDirectoryName(sourcePath)!,
                    UseShellExecute = false, CreateNoWindow = false, WindowStyle = ProcessWindowStyle.Hidden,
                },
            };
            process.StartInfo.ArgumentList.Add(sourcePath);
            process.StartInfo.ArgumentList.Add("-RubyStartup");
            process.StartInfo.ArgumentList.Add(scriptPath);
            process.StartInfo.Environment["CONSYSTO_SKETCHUP_SOURCE"] = sourcePath;
            process.StartInfo.Environment["CONSYSTO_SKETCHUP_OUTPUT"] = temporaryOutputPath;
            process.StartInfo.Environment["CONSYSTO_SKETCHUP_LOG"] = logPath;
            process.StartInfo.Environment["CONSYSTO_SKETCHUP_FORMAT"] = format.ToString();
            if (!process.Start()) throw new InvalidOperationException("Could not start the isolated SketchUp process.");
            var expectedStart = process.StartTime;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ConversionTimeout);
            try
            {
                var startupDeadline = DateTime.UtcNow.AddSeconds(90);
                var scriptStarted = false;
                while (!process.HasExited && DateTime.UtcNow < startupDeadline)
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    process.Refresh();
                    var hwnd = process.MainWindowHandle;
                    if (hwnd != IntPtr.Zero) _ = ShowWindow(hwnd, 0);
                    if (TryReadLog(logPath).Contains("CONSYSTO_START", StringComparison.Ordinal))
                    {
                        scriptStarted = true;
                        if (hwnd != IntPtr.Zero) _ = ShowWindow(hwnd, 0);
                        break;
                    }
                    await Task.Delay(500, timeout.Token);
                }
                if (!scriptStarted && !process.HasExited)
                    throw new TimeoutException("SketchUp started, but its Ruby export script did not run.");
                while (!process.HasExited)
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    var currentLog = TryReadLog(logPath);
                    if (currentLog.Contains("CONSYSTO_SUCCESS", StringComparison.Ordinal)
                        || currentLog.Contains("CONSYSTO_ERROR", StringComparison.Ordinal))
                        break;
                    await Task.Delay(250, timeout.Token);
                }

                var completedLog = TryReadLog(logPath);
                if (!process.HasExited && (completedLog.Contains("CONSYSTO_SUCCESS", StringComparison.Ordinal)
                    || completedLog.Contains("CONSYSTO_ERROR", StringComparison.Ordinal)))
                {
                    _ = process.CloseMainWindow();
                    using var gracefulShutdown = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                    try { await process.WaitForExitAsync(gracefulShutdown.Token); }
                    catch (OperationCanceledException) { StopOwnedProcess(process, expectedStart); }
                }
            }
            catch (OperationCanceledException)
            {
                StopOwnedProcess(process, expectedStart);
                cancellationToken.ThrowIfCancellationRequested();
                throw new TimeoutException($"SketchUp did not finish the {FormatName} export within five minutes.");
            }
            catch { StopOwnedProcess(process, expectedStart); throw; }

            var log = TryReadLog(logPath);
            if (log.Contains("CONSYSTO_ERROR", StringComparison.Ordinal))
            {
                var error = log.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                    .LastOrDefault(line => line.StartsWith("CONSYSTO_ERROR:", StringComparison.Ordinal));
                throw new InvalidOperationException(error is null ? $"SketchUp export failed (exit code {process.ExitCode})." : error[15..].Trim());
            }
            if (!log.Contains("CONSYSTO_SUCCESS", StringComparison.Ordinal))
                throw new InvalidOperationException("SketchUp exited without confirming that the export completed.");
            ValidateOutput(temporaryOutputPath);
            CommitOutput(temporaryOutputPath, outputPath);
        }
        finally { TryDelete(scriptPath); TryDelete(logPath); TryDelete(temporaryOutputPath); TryDelete(Path.ChangeExtension(temporaryOutputPath, ".mtl")); }
    }

    private void CommitOutput(string temporaryPath, string destinationPath)
    {
        if (format == SketchUpExportFormat.Obj)
        {
            var temporaryMaterial = Path.ChangeExtension(temporaryPath, ".mtl");
            if (File.Exists(temporaryMaterial))
            {
                var destinationMaterial = Path.ChangeExtension(destinationPath, ".mtl");
                if (File.Exists(destinationMaterial))
                    throw new IOException($"The OBJ material file already exists: {destinationMaterial}");
                var content = File.ReadAllText(temporaryPath);
                var materialReference = Path.GetFileName(destinationMaterial);
                var pattern = new Regex(@"(?im)^(\s*mtllib\s+).+$", RegexOptions.CultureInvariant);
                if (!pattern.IsMatch(content))
                    throw new InvalidOperationException("The OBJ export created an MTL file but did not reference it.");
                content = pattern.Replace(content, match => match.Groups[1].Value + materialReference, 1);
                File.WriteAllText(temporaryPath, content, new UTF8Encoding(false));
                var materialCopied = false;
                try
                {
                    File.Copy(temporaryMaterial, destinationMaterial, overwrite: false);
                    materialCopied = true;
                    File.Copy(temporaryPath, destinationPath, overwrite: false);
                }
                catch
                {
                    if (materialCopied) TryDelete(destinationMaterial);
                    throw;
                }
                return;
            }
        }
        File.Copy(temporaryPath, destinationPath, overwrite: false);
    }

    private string BuildRubyScript()
    {
        var options = format switch
        {
            SketchUpExportFormat.Collada => "{ :triangulated_faces => true, :doublesided_faces => false, :edges => false, :author_attribution => false, :preserve_instancing => true, :hidden_geometry => false, :texture_maps => false, :selectionset_only => false }",
            SketchUpExportFormat.Obj => "{ :units => 'mm', :triangulated_faces => true, :doublesided_faces => false, :edges => false, :texture_maps => false, :selectionset_only => false, :show_summary => false }",
            // FBX uses centimetres as its native unit. SketchUp 2022 writes UnitScaleFactor=1;
            // centimetre coordinates therefore preserve the physical model dimensions.
            SketchUpExportFormat.Fbx => "{ :units => 'cm', :triangulated_faces => true, :doublesided_faces => false, :texture_maps => false, :selectionset_only => false, :show_summary => false }",
            SketchUpExportFormat.ThreeDs => "{ :units => 'mm', :geometry => 'full_hierarchy', :doublesided_faces => false, :edges => false, :texture_maps => false, :selectionset_only => false, :show_summary => false }",
            SketchUpExportFormat.Dwg or SketchUpExportFormat.Dxf => "{ :acad_version => 'acad_2013', :faces_flag => true, :construction_geometry => false, :dimensions => false, :text => false, :edges => true, :materials => true, :show_summary => false }",
            _ => throw new ArgumentOutOfRangeException(nameof(format)),
        };

        return $$"""
            log_path = ENV.fetch('CONSYSTO_SKETCHUP_LOG')
            source_path = ENV.fetch('CONSYSTO_SKETCHUP_SOURCE')
            output_path = ENV.fetch('CONSYSTO_SKETCHUP_OUTPUT')
            format_name = ENV.fetch('CONSYSTO_SKETCHUP_FORMAT')
            model = nil
            units_provider = nil
            original_length_format = nil
            original_length_unit = nil
            begin
              File.open(log_path, 'w') { |file| file.puts 'CONSYSTO_START' }
              model = Sketchup.active_model
              raise 'SketchUp did not open the requested source model.' if model.nil? || model.path.to_s.empty?
              if format_name == 'Dwg' || format_name == 'Dxf'
                units_provider = model.options['UnitsOptions']
                original_length_format = units_provider['LengthFormat']
                original_length_unit = units_provider['LengthUnit']
                units_provider['LengthFormat'] = Length::Decimal
                units_provider['LengthUnit'] = Length::Millimeter
              end
              exported = model.export(output_path, {{options}})
              unless exported && File.file?(output_path) && File.size(output_path) > 0
                raise "SketchUp reported that the #{format_name} export did not complete."
              end
              File.open(log_path, 'a') { |file| file.puts 'CONSYSTO_SUCCESS' }
            rescue => error
              File.open(log_path, 'a') { |file| file.puts "CONSYSTO_ERROR:#{error.class}: #{error.message}" }
            ensure
              if !units_provider.nil?
                begin; units_provider['LengthFormat'] = original_length_format; rescue; end
                begin; units_provider['LengthUnit'] = original_length_unit; rescue; end
              end
              begin; model.close(true) unless model.nil?; rescue; end
              begin; Sketchup.send_action('quit:'); rescue; end
            end
            """;
    }
    private void ValidateOutput(string path)
    {
        switch (format)
        {
            case SketchUpExportFormat.Collada: ValidateCollada(path); break;
            case SketchUpExportFormat.Obj: ValidateObj(path); break;
            case SketchUpExportFormat.Fbx: ValidateFbx(path); break;
            case SketchUpExportFormat.ThreeDs: ValidateThreeDs(path); break;
            case SketchUpExportFormat.Dwg: ValidateDwg(path); break;
            case SketchUpExportFormat.Dxf: ValidateDxf(path); break;
            default: throw new ArgumentOutOfRangeException(nameof(format));
        }
    }

    private static void ValidateCollada(string path)
    {
        using var reader = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var document = XDocument.Load(reader);
        if (document.Root?.Name.LocalName != "COLLADA"
            || !document.Descendants().Any(x => x.Name.LocalName == "geometry")
            || !document.Descendants().Any(x => x.Name.LocalName == "instance_geometry")
            || !document.Descendants().Any(x => x.Name.LocalName == "triangles" || x.Name.LocalName == "polylist"))
            throw new InvalidOperationException("The COLLADA export contains no instanced mesh geometry.");
        var unit = document.Descendants().FirstOrDefault(x => x.Name.LocalName == "unit");
        if (unit is null || !double.TryParse((string?)unit.Attribute("meter"), NumberStyles.Float, CultureInfo.InvariantCulture, out var scale) || !double.IsFinite(scale) || scale <= 0)
            throw new InvalidOperationException("The COLLADA export does not declare a valid physical unit scale.");
    }

    private static void ValidateObj(string path)
    {
        var vertices = 0;
        var faces = 0;
        string? materialLibrary = null;
        foreach (var line in File.ReadLines(path))
        {
            var value = line.Trim();
            if (value.StartsWith("v ", StringComparison.Ordinal))
            {
                var coordinates = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (coordinates.Length < 4
                    || !double.TryParse(coordinates[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
                    || !double.TryParse(coordinates[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var y)
                    || !double.TryParse(coordinates[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var z)
                    || !double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z))
                    throw new InvalidOperationException("The OBJ export contains an invalid vertex coordinate.");
                vertices++;
            }
            else if (value.StartsWith("f ", StringComparison.Ordinal))
            {
                if (value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length < 4)
                    throw new InvalidOperationException("The OBJ export contains a face with fewer than three vertices.");
                faces++;
            }
            else if (value.StartsWith("mtllib ", StringComparison.OrdinalIgnoreCase))
            {
                materialLibrary = value[7..].Trim().Trim('"');
            }
        }

        if (vertices < 3 || faces == 0)
            throw new InvalidOperationException("The OBJ export does not contain a usable polygon mesh.");

        if (!string.IsNullOrWhiteSpace(materialLibrary))
        {
            var folder = Path.GetFullPath(Path.GetDirectoryName(path)!);
            var prefix = Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar;
            var materialPath = Path.GetFullPath(Path.Combine(folder, materialLibrary));
            if (!materialPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                || !File.Exists(materialPath) || new FileInfo(materialPath).Length == 0)
                throw new InvalidOperationException($"The OBJ material library is missing, empty, or points outside the output folder: {materialLibrary}");
        }
    }

    private static void ValidateFbx(string path)
    {
        var content = File.ReadAllText(path);
        if (!content.StartsWith("; FBX", StringComparison.Ordinal)
            || !Regex.IsMatch(content, @"Vertices:\s*\*\d+\s*\{\s*a:", RegexOptions.CultureInvariant)
            || !Regex.IsMatch(content, @"PolygonVertexIndex:\s*\*\d+\s*\{\s*a:", RegexOptions.CultureInvariant))
            throw new InvalidOperationException("The FBX export does not contain a readable ASCII mesh.");
        var match = Regex.Match(content, @"P:\s*""UnitScaleFactor"",\s*""double"",\s*""Number"",\s*"""",(?<scale>[-+0-9.eE]+)", RegexOptions.CultureInvariant);
        if (!match.Success || !double.TryParse(match.Groups["scale"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var scale)
            || !double.IsFinite(scale) || Math.Abs(scale - 1.0) > 1e-6)
            throw new InvalidOperationException("The FBX export does not declare the expected centimetre unit scale.");
    }

    private static void ValidateThreeDs(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length < 6 || BitConverter.ToUInt16(bytes, 0) != 0x4D4D || BitConverter.ToUInt32(bytes, 2) != bytes.Length)
            throw new InvalidOperationException("The 3DS export has an invalid main chunk.");
        var vertices = 0;
        var faces = 0;
        double? masterScale = null;
        ReadThreeDsChunks(bytes, 0, bytes.Length, ref vertices, ref faces, ref masterScale);
        if (vertices < 3 || faces == 0 || masterScale is null
            || !double.IsFinite(masterScale.Value) || Math.Abs(masterScale.Value - (1.0 / 25.4)) > 1e-6)
            throw new InvalidOperationException("The 3DS export does not contain a valid mesh with millimetre unit scale.");
    }

    private static void ReadThreeDsChunks(byte[] bytes, int start, int end, ref int vertices, ref int faces, ref double? masterScale)
    {
        var offset = start;
        while (offset + 6 <= end)
        {
            var id = BitConverter.ToUInt16(bytes, offset);
            var length = BitConverter.ToUInt32(bytes, offset + 2);
            if (length < 6 || length > end - offset) throw new InvalidOperationException("The 3DS export contains an invalid chunk length.");
            var chunkEnd = offset + checked((int)length);
            var child = offset + 6;
            if (id == 0x0100 && length >= 10) masterScale = BitConverter.ToSingle(bytes, child);
            else if (id == 0x4110 && length >= 8) { vertices += BitConverter.ToUInt16(bytes, child); child = chunkEnd; }
            else if (id == 0x4120 && length >= 8) { var count = BitConverter.ToUInt16(bytes, child); faces += count; child += 2 + count * 8; }
            else if (id == 0x4000) { while (child < chunkEnd && bytes[child] != 0) child++; child++; }
            if (child < chunkEnd && id is 0x4D4D or 0x3D3D or 0x4000 or 0x4100 or 0x4120 or 0xAFFF or 0xA200 or 0xA300 or 0xB000)
                ReadThreeDsChunks(bytes, child, chunkEnd, ref vertices, ref faces, ref masterScale);
            offset = chunkEnd;
        }
    }

    private static void ValidateDwg(string path)
    {
        using var stream = File.OpenRead(path);
        Span<byte> signature = stackalloc byte[6];
        if (stream.Length < 1024 || stream.Read(signature) != signature.Length
            || !signature.SequenceEqual("AC1027"u8))
            throw new InvalidOperationException("The DWG export is not a complete AutoCAD 2013 drawing.");
    }

    private static void ValidateDxf(string path)
    {
        var hasAcadVersion = false;
        var hasMillimeterUnits = false;
        var hasInsert = false;
        var hasMeshGeometry = false;
        using var reader = new StreamReader(path);
        string? codeLine;
        while ((codeLine = reader.ReadLine()) is not null)
        {
            var valueLine = reader.ReadLine();
            if (valueLine is null)
                break;

            var code = codeLine.Trim();
            var value = valueLine.Trim();
            if (code == "9" && value == "$ACADVER")
            {
                hasAcadVersion = reader.ReadLine()?.Trim() == "1"
                    && reader.ReadLine()?.Trim() == "AC1027";
            }
            else if (code == "9" && value == "$INSUNITS")
            {
                hasMillimeterUnits = reader.ReadLine()?.Trim() == "70"
                    && reader.ReadLine()?.Trim() == "4";
            }
            else if (code == "0")
            {
                hasInsert |= value == "INSERT";
                hasMeshGeometry |= value is "3DFACE" or "POLYLINE" or "LWPOLYLINE" or "MESH" or "SOLID";
            }
        }

        if (!hasAcadVersion || !hasMillimeterUnits || !hasInsert || !hasMeshGeometry)
            throw new InvalidOperationException("The DXF export is missing its AutoCAD version, millimeter units, or block mesh geometry.");
    }

    private static string? FindSketchUpExecutable()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "SketchUp");
        if (!Directory.Exists(root)) return null;
        return Directory.GetDirectories(root, "SketchUp *", SearchOption.TopDirectoryOnly)
            .Select(directory => new { Path = Path.Combine(directory, "SketchUp.exe"), Year = Regex.Match(Path.GetFileName(directory), @"\b(?<year>20\d{2})\b").Groups["year"].Value })
            .Where(item => File.Exists(item.Path) && int.TryParse(item.Year, NumberStyles.None, CultureInfo.InvariantCulture, out var year) && year >= 2022)
            .OrderByDescending(item => int.Parse(item.Year, CultureInfo.InvariantCulture))
            .Select(item => item.Path).FirstOrDefault();
    }

    private static string TryReadLog(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : string.Empty; }
        catch (IOException) { return string.Empty; }
        catch (UnauthorizedAccessException) { return string.Empty; }
    }

    private static void StopOwnedProcess(Process process, DateTime expectedStart)
    {
        try
        {
            process.Refresh();
            if (process.HasExited || !string.Equals(process.ProcessName, "SketchUp", StringComparison.OrdinalIgnoreCase) || process.StartTime != expectedStart) return;
            process.Kill(entireProcessTree: true);
            process.WaitForExit(10000);
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}


