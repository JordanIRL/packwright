using Packwright.Core.Models;
using Packwright.Core.Workflow;

namespace Packwright.App.ViewModels;

/// <summary>A box in the deployment flowchart, with how to draw it.</summary>
public sealed class FlowchartNodeViewModel(FlowNode node, bool isLast)
{
    public FlowNode Node { get; } = node;

    public string Title => Node.Title;

    public string Detail => Node.Detail;

    public bool HasDetail => Node.Detail.Length > 0;

    public bool IsStart => Node.Kind == FlowNodeKind.Start;

    public bool IsDecision => Node.Kind == FlowNodeKind.Decision;

    public bool IsDialog => Node.Kind == FlowNodeKind.Dialog;

    public bool IsToolkit => Node.Kind == FlowNodeKind.Toolkit;

    public bool IsPhase => Node.Kind == FlowNodeKind.Phase;

    public bool IsStep => Node.Kind == FlowNodeKind.Step;

    public bool IsEnd => Node.Kind == FlowNodeKind.End;

    /// <summary>Boxes drawn as cards: everything except phase headings.</summary>
    public bool IsBox => !IsPhase;

    public bool IsPre => Node.Phase == Phase.Pre;

    public bool IsMain => Node.Phase == Phase.Main;

    public bool IsPost => Node.Phase == Phase.Post;

    public bool IsSuccess => Node.Tone == "success";

    public bool IsWarning => Node.Tone == "warning";

    public bool IsError => Node.Tone == "error";

    public string Icon => Node.Kind switch
    {
        FlowNodeKind.Start => "circle-play",
        FlowNodeKind.Decision => "split",
        FlowNodeKind.Dialog => "message-square",
        FlowNodeKind.Toolkit => "cog",
        FlowNodeKind.Step => "circle-dot",
        FlowNodeKind.End => Node.Tone switch
        {
            "error" => "circle-x",
            "warning" => "clock",
            _ => "circle-check",
        },
        _ => "layers",
    };

    public string KindText => Node.Kind switch
    {
        FlowNodeKind.Start => "Start",
        FlowNodeKind.Decision => "Question",
        FlowNodeKind.Dialog => "People see",
        FlowNodeKind.Toolkit => "Toolkit",
        FlowNodeKind.Step => "Step",
        FlowNodeKind.End => "Ends",
        _ => string.Empty,
    };

    public bool HasCondition => Node.Condition.Length > 0;

    public string Condition => Node.Condition;

    public bool IsDisabled => Node.Disabled;

    public bool HasBranch => Node.HasBranch;

    public string BranchLabel => Node.BranchLabel;

    public FlowchartNodeViewModel? Branch { get; } = node.Branch is null ? null : new FlowchartNodeViewModel(node.Branch, true);

    public bool HasBranchNode => Branch is not null;

    public bool BranchRejoins => HasBranch && Branch is null;

    public bool HasConnector { get; } = !isLast;

    public static IReadOnlyList<FlowchartNodeViewModel> From(IReadOnlyList<FlowNode> nodes) =>
        nodes.Select((n, i) => new FlowchartNodeViewModel(n, i == nodes.Count - 1)).ToList();
}
