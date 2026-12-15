using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Weave.Appearance.Core;

public sealed record AppearanceReload(ulong ContentId, AppearanceReplayIntent Intent, EquipmentSnapshot? GameEquipment,
    AppearanceAutomationState? Automation, string? RuleKey, bool RestoreOnExit,
    ImmutableArray<DesignModSettings> ManualMods, ImmutableArray<DesignModSettings> AutomaticMods)
{
    private const string Key = "Weave.LocalAppearance.v1";
    private static readonly JsonSerializerOptions Options = new()
    {
        IgnoreReadOnlyProperties = true,
        Converters = { new StateConverter() },
    };

    private sealed class StateConverter : JsonConverter<AppearanceState>
    {
        public override AppearanceState Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
            => AppearanceState.Decode(reader.GetBytesFromBase64());
        public override void Write(Utf8JsonWriter writer, AppearanceState value, JsonSerializerOptions options)
            => writer.WriteBase64StringValue(value.Encode(false));
    }

    public void Save()
    {
        if (ContentId == 0 || !Intent.HasSelections && Automation is null && ManualMods.IsEmpty && AutomaticMods.IsEmpty)
        {
            Clear();
            return;
        }
        AppDomain.CurrentDomain.SetData(Key, JsonSerializer.SerializeToUtf8Bytes(this, Options));
    }

    public static bool Pending => AppDomain.CurrentDomain.GetData(Key) is byte[];
    public static void Clear() => AppDomain.CurrentDomain.SetData(Key, null);
    public static AppearanceReload? Take(ulong contentId)
    {
        if (AppDomain.CurrentDomain.GetData(Key) is not byte[] data) return null;
        Clear();
        var saved = JsonSerializer.Deserialize<AppearanceReload>(data, Options);
        return saved?.ContentId == contentId ? saved : null;
    }
}
