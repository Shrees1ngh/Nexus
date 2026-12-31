using System.Collections.ObjectModel;

namespace Nexus.Desktop.ViewModels;

public sealed class MessageTreeNodeView : BaseViewModel
{
    private bool _isExpanded;
    private bool _isSelected;
    private readonly Action<string, bool>? _onExpandedChanged;

    public MessageTreeNodeView(
        string nodeId,
        string label,
        int depth,
        bool hasParent,
        bool isLastChild,
        int count,
        string? channelKey,
        string? leafKey,
        bool isExpanded,
        bool isSelected,
        Action<string, bool>? onExpandedChanged = null)
    {
        NodeId = nodeId;
        Label = label;
        Depth = depth;
        HasParent = hasParent;
        IsLastChild = isLastChild;
        Count = count;
        ChannelKey = channelKey;
        LeafKey = leafKey;
        _isExpanded = isExpanded;
        _isSelected = isSelected;
        _onExpandedChanged = onExpandedChanged;
    }

    public string NodeId { get; }
    public string Label { get; }
    public int Depth { get; }
    public bool HasParent { get; }
    public bool IsLastChild { get; }
    public bool ShowParentContinuation => HasParent && !IsLastChild;
    public bool IsRoot => Depth == 0;
    public int Count { get; }
    public string CountDisplay => Count.ToString();
    public string? ChannelKey { get; }
    public string? LeafKey { get; }
    public ObservableCollection<MessageTreeNodeView> Children { get; } = [];
    public bool HasChildren => Children.Count > 0;
    public bool IsLeaf => Children.Count == 0;

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (SetProperty(ref _isExpanded, value))
            {
                _onExpandedChanged?.Invoke(NodeId, value);
            }
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}
