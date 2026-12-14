using System.Text.Json.Serialization;

namespace AcFunDanmu;

/// <summary>Source-generated serializers for the badge store, which keeps the library trim-safe.</summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(Dictionary<string, BadgeWatermark>))]
internal partial class BadgeJsonContext : JsonSerializerContext
{
}
