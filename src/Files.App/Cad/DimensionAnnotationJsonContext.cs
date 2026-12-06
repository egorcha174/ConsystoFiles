using System.Text.Json.Serialization;
using Consysto.CadPreview.Annotations;

namespace Files.App.Cad;

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(DimensionAnnotationDocument))]
internal sealed partial class DimensionAnnotationJsonContext : JsonSerializerContext
{
}
