using LMUPowerPack.Lmu;

namespace LMUPowerPack.App;

public partial class App
{
    private LmuWeekendSetupRequest GridPreviewRequest => (CurrentSeries?.Execution ?? SelectedContent.Execution).ToWeekendSetupRequest();
    private LmuGridPreview DisplayedGridPreview => GridPreviews.Find(selectedRoundId is { } id && EditorNode is { } node
        && careerCard?.Rounds.Any(round => round.Id == id) == true
            ? node.Build(VisibleContent.ContentVersion, VisibleContent.RulesVersion).ExecutionFor(id).ToWeekendSetupRequest()
            : GridPreviewRequest);
}
