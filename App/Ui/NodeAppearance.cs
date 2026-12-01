using System.Linq;
using LMUPowerPack.Domain;

namespace LMUPowerPack.App.Ui;

// Selection is deliberately independent: inspecting a locked node never makes it available.
public sealed record NodeAppearance(string CssClass, string Icon, string Label)
{
    public static NodeAppearance For(MapNode node, bool sample = false)
    {
        if (sample) return new("is-sample", "◇", "SAMPLE");
        if (node.Result is ResultState.Finished or ResultState.EditionCompleted)
            return new("is-completed", "✓", "COMPLETED");
        if (node.Result is ResultState.Dnf or ResultState.EditionAbandoned)
            return new("is-ended", "■", "ENDED");
        if (node.LockReasons.Contains(LockReason.Dlc))
            return new("is-dlc-missing", "⊘", "DLC MISSING");
        if (node.LockReasons.Any(reason => reason != LockReason.Unconfirmed))
            return new("is-rules-locked", "▣", "LOCKED");
        if (node.IsEnterable) return new("is-available", "▶", "AVAILABLE");
        return new("is-unconfirmed", "?", "UNCONFIRMED");
    }
}
