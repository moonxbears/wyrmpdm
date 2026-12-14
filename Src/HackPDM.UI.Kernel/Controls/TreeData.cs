using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using CommunityToolkit.Mvvm.ComponentModel;

using HackPDM.Core.Pdm;
using HackPDM.Infrastructure;
using HackPDM.Presentation.FileManager;
using HackPDM.UI.Contracts;

using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;

using Windows.UI.Text;

using TreeView = Microsoft.UI.Xaml.Controls.TreeView;

namespace HackPDM.Controls;

/// <summary>Observable folder tree node view-model implementing <see cref="IFolderTreeNodeInfo"/> for tree adorners.</summary>
[Bindable]
public sealed partial class TreeData : ObservableObject, IFolderTreeNodeInfo
{
	private static readonly bool[] s_emptyContinuations = [];

	private string? _cachedFullPath;
	private string? _cachedTooltipText;
	private int _cachedTooltipSubfolderCount = -1;

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( NameFontWeight ) )]
	public partial bool IsSelectedInTree { get; internal set; }

	[ObservableProperty] public partial bool IsLastSibling { get; private set; }
	[ObservableProperty] public partial bool[] AncestorContinuations { get; private set; }
	[ObservableProperty] public partial int BranchRevision { get; private set; }

	public TreeData( string? name )
	{
		this.Name = name;
		this.IsLastSibling = true;
		this.AncestorContinuations = s_emptyContinuations;
	}

	public TreeView? ParentTree { get; internal set; }
	public TreeViewNode? Node { get; internal set; }
	public TreeData? Parent => this.Node?.Depth <= 0 ? null : this.Node?.Parent?.LinkedData;
	public int? DirectoryId { get; set; }
	public FolderOriginKind Origin { get; internal set; }
	public int SiblingIndex { get; private set; }

	public string? Name {
		get => field ??= this.Depth < 0 ? null : PdmConstants.EmptyPlaceholder;
		set {
			field = value;
			this.InvalidateFullPathCache();
		}
	}

	public string? FullPath {
		get {
			if( this._cachedFullPath is not null ) {
				return this._cachedFullPath;
			}
			if( this.Depth < 0 ) {
				return null;
			}
			TreeData? parent = this.Parent;
			return this._cachedFullPath = parent is null ? this.Name : $"{parent.FullPath}\\{this.Name}";
		}
	}

	public int Depth => this.Node?.Depth ?? -1;
	public bool IsRootNode => this.Depth == 0;
	public int SubfolderCount => this.Node?.Children.Count ?? 0;
	public bool HasSubfolders => this.SubfolderCount > 0;
	public string SubfolderCountText => this.SubfolderCount > 0 ? this.SubfolderCount.ToString() : string.Empty;
	public Visibility SubfolderCountVisibility => this.HasSubfolders.ToVisibility();
	public FontWeight NameFontWeight => this.IsRootNode || this.IsSelectedInTree ? FontWeights.SemiBold : FontWeights.Normal;

	public string OriginLabel => this.Origin switch {
		FolderOriginKind.LocalOnly => "Local only",
		FolderOriginKind.RemoteOnly => "Server only",
		_ => "Synced",
	};

	public string TooltipText {
		get {
			int count = this.SubfolderCount;
			if( this._cachedTooltipText is not null && this._cachedTooltipSubfolderCount == count ) {
				return this._cachedTooltipText;
			}
			this._cachedTooltipSubfolderCount = count;
			return this._cachedTooltipText =
				$"{this.FullPath ?? this.Name}\n{this.OriginLabel}{( count > 0 ? $" · {count} subfolder{( count == 1 ? "" : "s" )}" : "" )}";
		}
	}

	public bool IsExpanded {
		get => this.Node?.IsExpanded ?? false;
		set {
			if( this.Node is null ) {
				return;
			}
			bool target = value && this.Node.Children.Count > 0;
			if( this.Node.IsExpanded == target ) {
				return;
			}
			this.Node.IsExpanded = target;
			this.NotifyBranchChanged();
		}
	}

	public bool IsOpenFolder => this.HasSubfolders && this.IsExpanded;

	internal void InvalidateFullPathCache()
	{
		this._cachedFullPath = null;
		this._cachedTooltipText = null;
		if( this.Node is not { Children.Count: > 0 } node ) {
			return;
		}
		for( int i = 0; i < node.Children.Count; i++ ) {
			node.Children[ i ].LinkedData.InvalidateFullPathCache();
		}
	}

	internal void ApplyPrecomputedBranchState( bool isLastSibling, bool[] ancestorContinuations, int siblingIndex, string? fullPath )
	{
		this.SiblingIndex = siblingIndex;
		this.IsLastSibling = isLastSibling;
		this.AncestorContinuations = ancestorContinuations;
		this._cachedFullPath = fullPath;
		this._cachedTooltipText = null;
		this.BranchRevision++;
	}

	internal void NotifyBranchChanged()
	{
		this._cachedTooltipText = null;
		this.BranchRevision++;
		this.OnPropertyChanged( nameof( this.IsExpanded ) );
		this.OnPropertyChanged( nameof( this.IsOpenFolder ) );
		this.OnPropertyChanged( nameof( this.HasSubfolders ) );
		this.OnPropertyChanged( nameof( this.SubfolderCount ) );
		this.OnPropertyChanged( nameof( this.SubfolderCountText ) );
		this.OnPropertyChanged( nameof( this.SubfolderCountVisibility ) );
		this.OnPropertyChanged( nameof( this.TooltipText ) );
	}
}

public static class TreeViewExtensions
{
	private static readonly ConditionalWeakTable<TreeViewNode, TreeData> s_linkedNodeData = new();

	extension( TreeViewNode node )
	{
		public TreeData LinkedData {
			get {
				if( node.Content is TreeData existing && ReferenceEquals( existing.Node, node ) ) {
					return existing;
				}
				TreeData? content = node.Content as TreeData;
				s_linkedNodeData.TryGetValue( node, out TreeData? linked );
				if( linked is not null && content is not null && linked != content ) {
					linked.Name ??= content.Name;
				}
				linked ??= content ?? new( "" );
				s_linkedNodeData.AddOrUpdate( node, linked );
				linked.Node = node;
				node.Content = linked;
				return linked;
			}
		}
	}

	extension( TreeViewNode? node )
	{
		public void UpdateBreadCrumbCollection( ObservableCollection<TreeData>? collection )
		{
			if( collection is null ) {
				return;
			}
			if( node is null ) {
				if( collection is RangeObservableCollection<TreeData> range ) {
					range.ClearIfNonEmpty();
				} else {
					collection.Clear();
				}
				return;
			}

			List<TreeViewNode> steps = node.GetNodePath();
			List<TreeData> items = new( steps.Count );
			for( int i = 0; i < steps.Count; i++ ) {
				items.Add( steps[ i ].LinkedData );
			}

			if( collection is RangeObservableCollection<TreeData> rangeCol ) {
				rangeCol.ReplaceAll( items );
				return;
			}
			collection.Clear();
			for( int i = 0; i < items.Count; i++ ) {
				collection.Add( items[ i ] );
			}
		}

		public List<TreeViewNode> GetNodePath()
		{
			List<TreeViewNode> path = [];
			for( TreeViewNode? current = node; current is { Depth: >= 0 }; current = current.Parent ) {
				path.Add( current );
			}
			path.Reverse();
			return path;
		}
	}

	extension( TreeData node )
	{
		public void EnsureVisible( TreeView tree )
		{
			ArgumentNullException.ThrowIfNull( node );
			ArgumentNullException.ThrowIfNull( tree );
			for( TreeData? current = node.Parent; current is not null; current = current.Parent ) {
				current.IsExpanded = true;
			}
			tree.SelectedNode = node.Node;
			( tree.ContainerFromNode( node.Node ) as TreeViewItem )?.StartBringIntoView();
		}
	}

	public static TreeData? FindTreeNode( this TreeView view, string path )
	{
		ArgumentNullException.ThrowIfNull( view );
		if( string.IsNullOrEmpty( path ) ) {
			return null;
		}
		string[] parts = path.Split( '\\', StringSplitOptions.RemoveEmptyEntries );
		if( parts.Length == 0 ) {
			return null;
		}

		TreeViewNode? node = FindByName( view.RootNodes, parts[ 0 ] );
		if( node is null && view.RootNodes.Count == 1 && string.Equals( parts[ 0 ], PwaPaths.Root, StringComparison.OrdinalIgnoreCase ) ) {
			node = view.RootNodes[ 0 ];
		}
		for( int p = 1; p < parts.Length && node is not null; p++ ) {
			node = FindByName( node.Children, parts[ p ] );
		}
		return node?.LinkedData;
	}

	public static void SetAllExpanded( this TreeView view, bool expanded )
	{
		ArgumentNullException.ThrowIfNull( view );
		for( int i = 0; i < view.RootNodes.Count; i++ ) {
			SetSubtreeExpanded( view.RootNodes[ i ], expanded, keepRootOpen: !expanded );
		}
	}

	private static TreeViewNode? FindByName( IList<TreeViewNode> nodes, string name )
	{
		for( int i = 0; i < nodes.Count; i++ ) {
			if( string.Equals( nodes[ i ].LinkedData.Name, name, StringComparison.OrdinalIgnoreCase ) ) {
				return nodes[ i ];
			}
		}
		return null;
	}

	private static void SetSubtreeExpanded( TreeViewNode node, bool expanded, bool keepRootOpen )
	{
		bool targetExpanded = ( keepRootOpen && node.Depth == 0 ) || expanded;
		if( node.Children.Count > 0 && node.IsExpanded != targetExpanded ) {
			node.LinkedData.IsExpanded = targetExpanded;
		}
		for( int i = 0; i < node.Children.Count; i++ ) {
			SetSubtreeExpanded( node.Children[ i ], expanded, keepRootOpen: false );
		}
	}
}

internal static class DirectoryTreeBuilder
{
	private const int DefaultSliceBudgetMs = 12;
	private const int SliceCheckBatch = 64;

	public static async Task BuildSlicedAsync(
		TreeView tree,
		TreePlanNode plan,
		int sliceBudgetMs = DefaultSliceBudgetMs,
		CancellationToken token = default )
	{
		ArgumentNullException.ThrowIfNull( tree );
		ArgumentNullException.ThrowIfNull( plan );
		if( token.IsCancellationRequested ) {
			return;
		}

		TreeViewNode rootNode = CreateNodeFromPlan( tree, plan );
		if( plan.Children.Count > 0 ) {
			Stack<(TreePlanNode Plan, TreeViewNode UiNode)> stack = new();
			stack.Push( (plan, rootNode) );
			TimeSpan budget = TimeSpan.FromMilliseconds( Math.Max( sliceBudgetMs, DefaultSliceBudgetMs ) );
			long sliceStart = Stopwatch.GetTimestamp();
			int opsInSlice = 0;

			while( stack.Count > 0 ) {
				if( token.IsCancellationRequested ) {
					return;
				}
				(TreePlanNode currentPlan, TreeViewNode currentUi) = stack.Pop();
				for( int i = 0; i < currentPlan.Children.Count; i++ ) {
					TreePlanNode childPlan = currentPlan.Children[ i ];
					TreeViewNode childUi = CreateNodeFromPlan( tree, childPlan );
					currentUi.Children.Add( childUi );
					if( childPlan.IsExpanded ) {
						childUi.IsExpanded = true;
					}
					if( childPlan.Children.Count > 0 ) {
						stack.Push( (childPlan, childUi) );
					}

					if( ++opsInSlice >= SliceCheckBatch ) {
						opsInSlice = 0;
						if( Stopwatch.GetElapsedTime( sliceStart ) >= budget ) {
							if( !await UiDispatcher.TryYieldSliceAsync( token ) ) {
								return;
							}
							sliceStart = Stopwatch.GetTimestamp();
						}
					}
				}
			}

			if( plan.IsExpanded ) {
				rootNode.IsExpanded = true;
			}
		}

		if( token.IsCancellationRequested ) {
			return;
		}
		tree.RootNodes.Clear();
		tree.RootNodes.Add( rootNode );
	}

	private static TreeViewNode CreateNodeFromPlan( TreeView tree, TreePlanNode plan )
	{
		TreeViewNode node = new();
		TreeData data = node.LinkedData;
		data.ParentTree = tree;
		data.Name = plan.Name;
		data.DirectoryId = plan.DirectoryId;
		data.Origin = plan.Origin;
		data.ApplyPrecomputedBranchState( plan.IsLastSibling, plan.AncestorContinuations, plan.SiblingIndex, plan.FullPath );
		return node;
	}
}