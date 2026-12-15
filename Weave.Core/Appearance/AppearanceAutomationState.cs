using System.Collections.Immutable;

namespace Weave.Appearance.Core;

public sealed record AppearanceAutomationEdit(AppearanceState State, bool Model, ulong ResetDyes);
public sealed record AppearanceAutomationState(AppearanceReplayIntent Original, ImmutableArray<AppearanceAutomationEdit> Manual)
{
    public static AppearanceAutomationState Begin(AppearanceReplayIntent original) => new(original, []);
    public AppearanceReplayIntent Baseline => Manual.Aggregate(Original, (current, edit) => current.Merge(edit.State, edit.Model, edit.ResetDyes));
    public AppearanceReplayIntent Apply(AppearanceReplayIntent design) => Apply(new DesignApplication(design.State, design.OwnModel, new()));
    public AppearanceReplayIntent Apply(DesignApplication design, bool respectManual = false)
    {
        var initial = respectManual ? design.ApplyTo(AppearanceReplayIntent.Empty).Merge(Original.State, Original.OwnModel) : design.ApplyTo(Original);
        return Manual.Aggregate(initial, (current, edit) => current.Merge(edit.State, edit.Model, edit.ResetDyes));
    }
    public AppearanceAutomationState Edit(AppearanceState patch, bool model, ulong resetDyes = 0) => this with { Manual = Manual.Add(new(patch, model, resetDyes)) };
    public AppearanceAutomationState FollowGameEquipment(EquipmentSnapshot previous, EquipmentSnapshot current) => this with
    {
        Original = Original.FollowGameEquipment(previous, current),
        Manual = Manual.Select(edit => edit with
        {
            State = AppearanceReplayIntent.Empty.Merge(edit.State, edit.Model).FollowGameEquipment(previous, current).State,
        }).ToImmutableArray(),
    };
}
