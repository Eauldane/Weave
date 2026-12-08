using System.Collections.Immutable;

namespace Weave.Appearance.Core;

public enum DesignModState { Keep, Inherited, Disabled, Enabled, Toggle, RemoveTemporary }
public enum DesignOptionState { Keep, Disabled, Enabled, Toggle }
public sealed record DesignOption(Guid Id, string Name, DesignOptionState State);
public sealed record DesignModGroup(Guid Id, string Name, ImmutableArray<DesignOption> Options, bool DisableUnknown);
public sealed record DesignModSettings(Guid Id, string Directory, string Name, DesignModState State,
    int? Priority, ImmutableArray<DesignModGroup> Groups);
