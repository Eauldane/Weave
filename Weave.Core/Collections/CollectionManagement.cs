using System.Collections.Immutable;

namespace Weave.Core;

public sealed partial record LibraryState
{
    public LibraryState AddCollection(string name, ActorRuleContext? activeCharacter = null)
    {
        var collection = ModCollection.Create(CollectionName(name));
        var state = this with { Collections = Collections.Add(collection), SelectedCollection = collection.Id };
        if (activeCharacter is not { Self: true, Player: true } actor || string.IsNullOrWhiteSpace(actor.Name)) return state;
        var firstName = actor.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
        if (!collection.Name.Equals(actor.Name, StringComparison.OrdinalIgnoreCase)
            && !collection.Name.Equals(firstName, StringComparison.OrdinalIgnoreCase)) return state;
        return state.SetAssignment(actor.Name, new(ActorRuleScope.Character, actor.Name, actor.World) { PlayerNameOnly = true }, collection.Id);
    }

    public LibraryState SetAssignment(string name, ActorRuleTarget target, Guid? collection, bool assigned = true)
    {
        if (collection is { } id) FindCollection(id);
        var rules = Assignments.RemoveAll(rule => rule.Target == target);
        if (assigned) rules = rules.Add(new(Guid.NewGuid(), name, target, collection));
        return this with { Assignments = rules };
    }

    public LibraryState RenameCollection(Guid id, string name)
    {
        var source = FindCollection(id);
        return this with { Collections = Collections.SetItem(Collections.IndexOf(source), source with { Name = CollectionName(name) }) };
    }

    public LibraryState DuplicateCollection(Guid id, string name)
    {
        var source = FindCollection(id);
        var copy = source with { Id = Guid.NewGuid(), Name = CollectionName(name) };
        return this with { Collections = Collections.Add(copy), SelectedCollection = copy.Id };
    }

    public LibraryState RemoveCollection(Guid id)
    {
        FindCollection(id);
        if (Collections.Length == 1) throw new InvalidOperationException("The library requires one collection.");
        var remaining = Collections.Where(c => c.Id != id).Select(c => c with { Parents = c.Parents.Remove(id) }).ToImmutableArray();
        return this with
        {
            Collections = remaining,
            SelectedCollection = SelectedCollection == id ? remaining[0].Id : SelectedCollection,
            DefaultAssignment = DefaultAssignment?.Collection == id ? null : DefaultAssignment,
            InterfaceCollection = InterfaceCollection == id ? Guid.Empty : InterfaceCollection,
            Assignments = Assignments.Where(r => r.Collection != id).ToImmutableArray(),
        };
    }

    private ModCollection FindCollection(Guid id) => Collections.SingleOrDefault(c => c.Id == id)
        ?? throw new KeyNotFoundException("Collection is unavailable.");

    private static string CollectionName(string name) => string.IsNullOrWhiteSpace(name)
        ? throw new ArgumentException("Collection name is empty.", nameof(name)) : name.Trim();
}
