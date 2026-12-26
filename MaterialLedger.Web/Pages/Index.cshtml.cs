using MaterialLedger.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MaterialLedger.Web.Pages;

[Authorize]
public class IndexModel(WorkQueueQueryService workQueue, OpenNestCutNestService cutNests) : PageModel
{
    public WorkQueueSummary Summary { get; private set; } = new()
    {
        AvailableMaterialCount = 0,
        ApprovalNeededCount = 0,
        ReadyForCuttingCount = 0,
        CutResultNeededCount = 0,
        AttentionNeededCount = 0,
        RecentWork = [],
        WaitingCuts = []
    };

    public OpenNestCutLookup NestCut { get; private set; } = OpenNestCutLookup.None;

    /// <summary>Operators and managers record cut results, so only they see the waiting cuts.</summary>
    public bool CanRecordCutResults => User?.IsInRole("Operator") == true || User?.IsInRole("Manager") == true;

    public async Task OnGetAsync()
    {
        Summary = await workQueue.GetAsync();
        // Only open holds on screen; a closed hold on a cut nest needs nothing. One lookup covers both lists.
        var nestIds = Summary.RecentWork.Where(x => x.IsOpenHold).Select(x => x.OpenNestNestId);
        if (CanRecordCutResults)
            nestIds = nestIds.Concat(Summary.WaitingCuts.Select(x => x.OpenNestNestId));
        NestCut = await cutNests.FindCutAmongAsync(
            nestIds.OfType<Guid>(),
            HttpContext?.RequestAborted ?? default);
    }

    public bool ShowNestCut(WorkQueueItem work) => work.IsOpenHold && NestCut.IsCut(work.OpenNestNestId);
}
