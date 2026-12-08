using System.Text.Json;
using System.Text.Json.Nodes;
using Dalamud.Bindings.ImGui;
using Weave.Core;
using Weave.Core.Import;

namespace Weave;

public sealed partial class ModsPanel
{
    private string newModName = "", authorDocument = "meta.json", authorOriginal = "", authorText = "", authorError = "";
    private Guid? authorMod;
    private readonly Dictionary<(Guid, string), (string Original, string Text)> authorDrafts = new();
    private JsonObject? authorRoot;
    private int authorOption = -1;
    private int authorGroup = -1;
    private string authorGamePath = "", authorSwapPath = "";
    private static readonly JsonSerializerOptions AuthorJson = new() { WriteIndented = true };

    private void DrawCreateMod()
    {
        if (ImGui.Button("New mod...")) ImGui.OpenPopup("CreateMod");
        if (!ImGui.BeginPopup("CreateMod")) return;
        ImGui.InputText("Name", ref newModName, 256);
        ImGui.BeginDisabled(Busy || loadFailed || string.IsNullOrWhiteSpace(newModName));
        if (ImGui.Button("Create"))
        {
            var name = newModName;
            void Create()
            {
                operation = Task.Run<Action>(() =>
                {
                    var mod = ModAuthoring.Create(importer, name);
                    return () =>
                    {
                        loaded.Add(mod.Id, mod);
                        library = library with { Mods = library.Mods.Add(new(mod.Id, mod.Directory) { ArchiveDirectory = mod.ArchiveDirectory, Folder = modFolderTab ?? "" }) };
                        Changed(); SelectConflictMod(mod.Id); SaveLibrary(); authorMod = null;
                    };
                });
            }
            if (!RequireModStorage(Create)) Create();
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndDisabled(); ImGui.EndPopup();
    }

    private void LoadAuthorDocument(ModReference reference, string document)
    {
        if (authorMod is { } previousId) authorDrafts[(previousId, authorDocument)] = (authorOriginal, authorText);
        authorMod = reference.Id; authorDocument = document; authorOption = -1; authorGroup = -1; authorError = "";
        try
        {
            authorOriginal = ModAuthoring.Read(reference.Directory, document);
            authorText = authorOriginal;
            if (authorDrafts.TryGetValue((reference.Id, document), out var draft)) { authorOriginal = draft.Original; authorText = draft.Text; }
            authorRoot = JsonNode.Parse(authorText, documentOptions: new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip })!.AsObject();
            authorText = authorRoot.ToJsonString(AuthorJson);
        }
        catch (Exception e) { authorRoot = null; authorError = e.Message; }
    }

    private void DrawModAuthoring(ModReference reference)
    {
        if (authorMod != reference.Id) LoadAuthorDocument(reference, "meta.json");
        ImGui.TextWrapped(reference.Directory);
        if (ImGui.BeginCombo("Document", authorDocument))
        {
            foreach (var document in ModAuthoring.Documents(reference.Directory).Concat(authorDrafts.Keys.Where(key => key.Item1 == reference.Id).Select(key => key.Item2)).Distinct().Order())
                if (ImGui.Selectable(document, document == authorDocument)) LoadAuthorDocument(reference, document);
            ImGui.EndCombo();
        }
        if (ImGui.Button("Discard / reload")) { authorDrafts.Remove((reference.Id, authorDocument)); authorMod = null; LoadAuthorDocument(reference, authorDocument); }
        ImGui.SameLine();
        ImGui.BeginDisabled(Busy || loadFailed || authorRoot is null);
        if (ImGui.Button("Save mod")) SaveAuthorDocument(reference);
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("Open folder")) System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(reference.Directory) { UseShellExecute = true });
        if (authorError.Length > 0) ImGui.TextWrapped(authorError);
        if (authorRoot is null) return;
        if (authorDocument == "meta.json")
            foreach (var field in new[] { "Name", "Author", "Version", "Website", "Description" }) AuthorString(authorRoot, field);
        if (authorDocument == "meta.json")
        {
            if (ImGui.Button("Add option group"))
            {
                var group = new JsonObject { ["Id"] = Guid.NewGuid().ToString(), ["Name"] = "Options", ["Type"] = "Single", ["Priority"] = 0, ["DefaultSettings"] = 0, ["Options"] = new JsonArray() };
                if (int.TryParse(authorRoot["FileVersion"]?.ToString(), out var fileVersion) && fileVersion >= 4)
                {
                    var groups = authorRoot["Groups"] as JsonArray;
                    if (groups is null) { groups = new(); authorRoot["Groups"] = groups; }
                    groups.Add(group); authorGroup = groups.Count - 1; SyncAuthorText();
                }
                else
                {
                authorDrafts[(reference.Id, authorDocument)] = (authorOriginal, authorText);
                var index = 1;
                var documents = ModAuthoring.Documents(reference.Directory);
                while (documents.Any(d => d.StartsWith($"group_{index:D3}_", StringComparison.Ordinal)) || authorDrafts.Keys.Any(key => key.Item1 == reference.Id && key.Item2.StartsWith($"group_{index:D3}_", StringComparison.Ordinal))) index++;
                authorDocument = $"group_{index:D3}_options.json"; authorOriginal = "";
                authorRoot = group;
                SyncAuthorText();
                }
            }
        }
        if (int.TryParse(authorRoot["FileVersion"]?.ToString(), out var version) && version >= 4 && authorRoot["DefaultData"] is null)
            authorRoot["DefaultData"] = ModAuthoring.EmptyData();
        var container = authorRoot["DefaultData"] as JsonObject ?? authorRoot;
        var groupRoot = authorRoot;
        if (authorRoot["Groups"] is JsonArray inlineGroups)
        {
            if (ImGui.BeginCombo("Group", authorGroup >= 0 && authorGroup < inlineGroups.Count ? inlineGroups[authorGroup]?["Name"]?.ToString() ?? "" : "Default"))
            {
                if (ImGui.Selectable("Default", authorGroup == -1)) { authorGroup = -1; authorOption = -1; }
                for (var i = 0; i < inlineGroups.Count; i++)
                    if (ImGui.Selectable((inlineGroups[i]?["Name"]?.ToString() ?? "Group") + "##" + i, authorGroup == i)) { authorGroup = i; authorOption = -1; }
                ImGui.EndCombo();
            }
            if (authorGroup >= 0 && authorGroup < inlineGroups.Count) groupRoot = inlineGroups[authorGroup]!.AsObject();
        }
        if (groupRoot["Options"] is JsonArray options)
        {
            ImGui.PushID("GroupEditor");
            AuthorString(groupRoot, "Name");
            var type = groupRoot["Type"]?.ToString() ?? "Single";
            if (type is "Single" or "Multi")
            {
                if (ImGui.BeginCombo("Group type", type))
                {
                    foreach (var value in new[] { "Single", "Multi" })
                        if (ImGui.Selectable(value, value == type)) { groupRoot["Type"] = value; groupRoot["DefaultSettings"] = 0; SyncAuthorText(); }
                    ImGui.EndCombo();
                }
                DrawAuthorDefaults(groupRoot, options, type);
                if (ImGui.Button("Add option") && (type == "Single" || options.Count < 32))
                {
                    var option = ModAuthoring.EmptyData(); option["Name"] = $"Option {options.Count + 1}"; option["Id"] = Guid.NewGuid().ToString();
                    options.Add(option); authorOption = options.Count - 1; SyncAuthorText();
                }
            }
            if (ImGui.BeginCombo("Option", authorOption >= 0 && authorOption < options.Count ? options[authorOption]?["Name"]?.ToString() ?? "" : "Select option"))
            {
                for (var i = 0; i < options.Count; i++)
                    if (ImGui.Selectable((options[i]?["Name"]?.ToString() ?? "Option") + "##" + i, authorOption == i)) authorOption = i;
                ImGui.EndCombo();
            }
            container = authorOption >= 0 && authorOption < options.Count ? options[authorOption]!.AsObject() : new JsonObject();
            if (authorOption >= 0 && authorOption < options.Count)
            {
                ImGui.PushID("OptionEditor");
                AuthorString(container, "Name");
                if (ImGui.Button("Remove option"))
                {
                    if (ulong.TryParse(groupRoot["DefaultSettings"]?.ToString() ?? "0", out var defaults))
                    {
                        if (type == "Single") defaults = defaults == (ulong)authorOption ? 0 : defaults > (ulong)authorOption ? defaults - 1 : defaults;
                        else if (type == "Multi" && authorOption < 32)
                        {
                            var lower = (1UL << authorOption) - 1;
                            defaults = (defaults & lower) | ((defaults >> (authorOption + 1)) << authorOption);
                        }
                        if (type is "Single" or "Multi") groupRoot["DefaultSettings"] = defaults;
                    }
                    options.RemoveAt(authorOption); authorOption = -1; SyncAuthorText(); container = new();
                }
                ImGui.PopID();
            }
            ImGui.PopID();
        }
        var editableData = authorDocument != "meta.json" || authorRoot["DefaultData"] is JsonObject;
        if (groupRoot["Options"] is JsonArray) editableData = authorOption >= 0 && (groupRoot["Type"]?.ToString() is "Single" or "Multi");
        if (editableData && container["Files"] is null) { container["Files"] = new JsonObject(); SyncAuthorText(); }
        if (editableData && container["Files"] is JsonObject files)
        {
                ImGui.Separator(); ImGui.TextUnformatted("Files");
            foreach (var entry in files.ToArray())
            {
                ImGui.PushID(entry.Key); if (ImGui.SmallButton("Remove")) { files.Remove(entry.Key); SyncAuthorText(); }
                ImGui.SameLine(); ImGui.TextWrapped(entry.Key + " -> " + entry.Value); ImGui.PopID();
            }
            ImGui.InputText("Game path", ref authorGamePath, 1024);
            if (ImGui.Button("Add replacement..."))
            {
                var path = authorGamePath; var root = authorRoot;
                dialogs.OpenFileDialog("Replacement file", ".*", (accepted, source) =>
                {
                    if (!accepted || authorRoot != root || authorMod != reference.Id) return;
                    try
                    {
                        CommonSync.Contracts.CanonicalCodec.ValidateResourcePath(path);
                        if (container["FileSwaps"] is JsonObject oldSwaps) oldSwaps.Remove(path);
                        files[path] = ModAuthoring.CopyAsset(reference.Directory, source); SyncAuthorText(); authorError = "";
                    }
                    catch (Exception e) { authorError = e.Message; }
                });
            }
            if (container["FileSwaps"] is JsonObject currentSwaps)
                foreach (var swap in currentSwaps.ToArray())
                {
                    ImGui.PushID("swap" + swap.Key);
                    if (ImGui.SmallButton("Remove")) { currentSwaps.Remove(swap.Key); SyncAuthorText(); }
                    ImGui.SameLine(); ImGui.TextWrapped(swap.Key + " -> " + swap.Value); ImGui.PopID();
                }
            ImGui.InputText("Replacement game path", ref authorSwapPath, 1024);
            if (ImGui.Button("Add swap"))
            {
                try
                {
                    CommonSync.Contracts.CanonicalCodec.ValidateResourcePath(authorGamePath);
                    CommonSync.Contracts.CanonicalCodec.ValidateResourcePath(authorSwapPath);
                    var swaps = container["FileSwaps"] as JsonObject;
                    if (swaps is null) { swaps = new(); container["FileSwaps"] = swaps; }
                    files.Remove(authorGamePath); swaps[authorGamePath] = authorSwapPath; SyncAuthorText(); authorError = "";
                }
                catch (Exception e) { authorError = e.Message; }
            }
        }
        if (ImGui.CollapsingHeader("JSON"))
            if (ImGui.InputTextMultiline("##AuthorJson", ref authorText, 1024 * 1024, new(0, 300)))
            {
                try { authorRoot = JsonNode.Parse(authorText)!.AsObject(); authorError = ""; }
                catch (Exception e) { authorError = e.Message; }
            }
    }

    private void AuthorString(JsonObject obj, string field)
    {
        var value = obj[field]?.ToString() ?? "";
        if (ImGui.InputText(field, ref value, 16384)) { obj[field] = value; SyncAuthorText(); }
    }

    private void DrawAuthorDefaults(JsonObject group, JsonArray options, string type)
    {
        if (!ulong.TryParse(group["DefaultSettings"]?.ToString() ?? "0", out var selection)) return;
        string Name(int index) => options[index]?["Name"]?.ToString() is { Length: > 0 } name ? name : $"Option {index + 1}";
        if (type == "Single")
        {
            var preview = selection < (ulong)options.Count ? Name((int)selection) : "No option";
            if (!ImGui.BeginCombo("Default selection", preview)) return;
            for (var i = 0; i < options.Count; i++)
            {
                ImGui.PushID(i);
                if (ImGui.Selectable(Name(i), selection == (ulong)i)) { group["DefaultSettings"] = (ulong)i; SyncAuthorText(); }
                ImGui.PopID();
            }
            ImGui.EndCombo();
            return;
        }
        var names = Enumerable.Range(0, Math.Min(options.Count, 32)).Where(i => (selection & (1UL << i)) != 0).Select(Name).ToArray();
        var summary = names.Length == 0 ? (selection == 0 ? "None" : "Unknown options") : names.Length <= 2 ? string.Join(", ", names) : $"{names.Length} options selected";
        if (!ImGui.BeginCombo("Default selection", summary)) return;
        for (var i = 0; i < Math.Min(options.Count, 32); i++)
        {
            ImGui.PushID(i);
            var enabled = (selection & (1UL << i)) != 0;
            if (ImGui.Checkbox(Name(i), ref enabled))
            {
                selection = enabled ? selection | (1UL << i) : selection & ~(1UL << i);
                group["DefaultSettings"] = selection; SyncAuthorText();
            }
            ImGui.PopID();
        }
        ImGui.EndCombo();
    }

    private void SyncAuthorText() => authorText = authorRoot!.ToJsonString(AuthorJson);

    private void SaveAuthorDocument(ModReference reference)
    {
        var document = authorDocument; var original = authorOriginal; var text = authorText;
        var previous = loaded.GetValueOrDefault(reference.Id)?.Definition;
        operation = Task.Run<Action>(() =>
        {
            var mod = ModAuthoring.Save(reference.Directory, reference.Id, document, original, text);
            return () =>
            {
                var updated = library.UpdateMod(mod, previous);
                library = updated.Library; loaded[reference.Id] = mod; loadErrors.Remove(reference.Id);
                updatedMod = reference.Id; resetSelections = updated.Resets; Changed();
                authorDrafts.Remove((reference.Id, document));
                if (authorMod == reference.Id && authorDocument == document) { authorMod = null; LoadAuthorDocument(reference, document); }
                status = "Mod saved";
            };
        });
    }
}
