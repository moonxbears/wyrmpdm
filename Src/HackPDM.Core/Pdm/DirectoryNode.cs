using System.ComponentModel;

using HackPDM.Core.Primitives;

namespace HackPDM.Core.Pdm;

/// <summary>Identifies a folder selected in the directory tree without holding UI types.</summary>
[Bindable( true )]
public sealed record DirectoryRef( string Name, int DirectoryId, string TreePath, bool IsRemoteOnly, bool IsDeleted = false );

/// <summary>One folder in the merged remote + local directory tree.</summary>
[Bindable( true )]
public sealed class DirectoryNode( string name, int directoryId = 0 )
{
	private static readonly Comparison<DirectoryNode> s_byNameDeterministic = static ( a, b ) => {
		int cmp = StringComparer.OrdinalIgnoreCase.Compare( a.Name, b.Name );
		return cmp != 0 ? cmp : StringComparer.Ordinal.Compare( a.Name, b.Name );
	};
	private static readonly IComparer<DirectoryNode> s_nameComparer = Comparer<DirectoryNode>.Create( s_byNameDeterministic );

	public string Name { get; } = name;
	public int DirectoryId { get; } = directoryId;
	public bool ExistsLocally { get; set; }
	public bool IsDeleted { get; set; }
	public List<DirectoryNode> Children { get; } = [];
	public bool IsRemote => DirectoryId != 0;

	public DirectoryNode? FindChild( string childName )
	{
		DirectoryNode? fallback = null;
		bool checkIgnoreCase = !OperatingSystem.IsWindows();
		foreach( DirectoryNode child in Children ) {
			if( string.Equals( child.Name, childName, PwaPaths.PathComparison ) )
				return child;
			if( checkIgnoreCase && fallback is null
				&& string.Equals( child.Name, childName, StringComparison.OrdinalIgnoreCase ) )
				fallback = child;
		}
		return fallback;
	}

	public DirectoryNode? FindBySegments( ReadOnlySpan<string> segmentsBelowRoot )
	{
		DirectoryNode current = this;
		foreach( string segment in segmentsBelowRoot ) {
			if( current.FindChild( segment ) is not { } next )
				return null;
			current = next;
		}
		return current;
	}

	public bool EnsureLocalPath( ReadOnlySpan<string> segmentsBelowRoot )
	{
		bool changed = !ExistsLocally;
		ExistsLocally = true;
		DirectoryNode current = this;
		foreach( string segment in segmentsBelowRoot ) {
			DirectoryNode? child = current.FindChild( segment );
			if( child is null ) {
				child = new DirectoryNode( segment ) { ExistsLocally = true };
				int idx = current.Children.BinarySearch( child, s_nameComparer );
				current.Children.Insert( idx < 0 ? ~idx : idx, child );
				changed = true;
			} else if( !child.ExistsLocally ) {
				child.ExistsLocally = true;
				changed = true;
			}
			current = child;
		}
		return changed;
	}

	public bool MarkLocalDeleted( ReadOnlySpan<string> segmentsBelowRoot )
	{
		if( segmentsBelowRoot.IsEmpty )
			return false;
		DirectoryNode? parent = FindBySegments( segmentsBelowRoot[ ..^1 ] );
		DirectoryNode? target = parent?.FindChild( segmentsBelowRoot[ ^1 ] );
		if( parent is null || target is null )
			return false;
		return !target.IsRemote ? parent.Children.Remove( target ) : ClearLocalRecursive( target );
	}

	public void SortRecursive()
	{
		Stack<DirectoryNode> stack = new();
		stack.Push( this );
		while( stack.Count > 0 ) {
			DirectoryNode current = stack.Pop();
			if( current.Children.Count > 1 ) {
				current.Children.Sort( s_byNameDeterministic );
			}
			for( int i = 0; i < current.Children.Count; i++ ) {
				stack.Push( current.Children[ i ] );
			}
		}
	}

	public int CountRecursive()
	{
		int count = 0;
		Stack<DirectoryNode> stack = new();
		stack.Push( this );
		while( stack.Count > 0 ) {
			DirectoryNode current = stack.Pop();
			count++;
			for( int i = 0; i < current.Children.Count; i++ ) {
				stack.Push( current.Children[ i ] );
			}
		}
		return count;
	}

	public DirectoryNode? Filter( string? query )
	{
		string term = query?.Trim() ?? "";
		return term.Length == 0 ? this : FilterNode( this, term );
	}

	private static bool ClearLocalRecursive( DirectoryNode node )
	{
		bool changed = false;
		Stack<DirectoryNode> stack = new();
		stack.Push( node );
		while( stack.Count > 0 ) {
			DirectoryNode current = stack.Pop();
			if( current.ExistsLocally ) {
				current.ExistsLocally = false;
				changed = true;
			}
			for( int i = current.Children.Count - 1; i >= 0; i-- ) {
				DirectoryNode child = current.Children[ i ];
				if( !child.IsRemote ) {
					current.Children.RemoveAt( i );
					changed = true;
				} else {
					stack.Push( child );
				}
			}
		}
		return changed;
	}

	private static DirectoryNode? FilterNode( DirectoryNode root, string term )
	{
		Stack<FilterFrame> stack = new();
		stack.Push( new FilterFrame( root, isRoot: true ) );

		while( stack.Count > 0 ) {
			FilterFrame top = stack.Peek();
			if( top.NextChildIndex < top.Node.Children.Count ) {
				DirectoryNode child = top.Node.Children[ top.NextChildIndex++ ];
				stack.Push( new FilterFrame( child, isRoot: false ) );
				continue;
			}

			stack.Pop();
			DirectoryNode? result;
			if( top.MatchedChildren is { Count: > 0 } matched ) {
				result = CopyShallow( top.Node );
				result.Children.AddRange( matched );
			} else if( ( !top.IsRoot || top.Node.Children.Count == 0 )
				&& top.Node.Name.Contains( term, StringComparison.OrdinalIgnoreCase ) ) {
				result = CloneDeep( top.Node );
			} else {
				result = null;
			}

			if( stack.Count == 0 ) {
				return result;
			}
			if( result is not null ) {
				( stack.Peek().MatchedChildren ??= [] ).Add( result );
			}
		}
		return null;
	}

	private static DirectoryNode CopyShallow( DirectoryNode node )
		=> new( node.Name, node.DirectoryId ) {
			ExistsLocally = node.ExistsLocally,
			IsDeleted = node.IsDeleted,
		};

	private static DirectoryNode CloneDeep( DirectoryNode root )
	{
		DirectoryNode rootCopy = CopyShallow( root );
		Stack<(DirectoryNode Source, DirectoryNode Copy)> stack = new();
		stack.Push( (root, rootCopy) );
		while( stack.Count > 0 ) {
			(DirectoryNode source, DirectoryNode copy) = stack.Pop();
			if( source.Children.Count == 0 ) {
				continue;
			}
			copy.Children.Capacity = source.Children.Count;
			for( int i = 0; i < source.Children.Count; i++ ) {
				DirectoryNode child = source.Children[ i ];
				DirectoryNode childCopy = CopyShallow( child );
				copy.Children.Add( childCopy );
				if( child.Children.Count > 0 ) {
					stack.Push( (child, childCopy) );
				}
			}
		}
		return rootCopy;
	}

	private sealed class FilterFrame( DirectoryNode node, bool isRoot )
	{
		public DirectoryNode Node { get; } = node;
		public bool IsRoot { get; } = isRoot;
		public int NextChildIndex { get; set; }
		public List<DirectoryNode>? MatchedChildren { get; set; }
	}
}

/// <summary>Merges local-only folders into a server directory tree.</summary>
public static class DirectoryTreeMerger
{
	public static void AddLocalDirectories( DirectoryNode root, IEnumerable<string> localTreePaths )
	{
		Dictionary<DirectoryNode, (Dictionary<string, DirectoryNode> Exact, Dictionary<string, DirectoryNode> RemoteCi)>
			childMaps = [];
		foreach( string path in localTreePaths ) {
			DirectoryNode node = root;
			string[] segments = path.Split( PwaPaths.AnySeparator, StringSplitOptions.RemoveEmptyEntries );
			for( int i = 1; i < segments.Length; i++ ) {
				string segment = segments[ i ];
				if( !childMaps.TryGetValue( node, out (Dictionary<string, DirectoryNode> Exact, Dictionary<string, DirectoryNode> RemoteCi) pair ) ) {
					Dictionary<string, DirectoryNode> exactMap = new( node.Children.Count, PwaPaths.PathComparer );
					Dictionary<string, DirectoryNode> remoteMap = new( StringComparer.OrdinalIgnoreCase );
					foreach( DirectoryNode existing in node.Children ) {
						exactMap.TryAdd( existing.Name, existing );
						if( existing.IsRemote )
							remoteMap.TryAdd( existing.Name, existing );
					}
					pair = childMaps[ node ] = (exactMap, remoteMap);
				}
				if( !pair.Exact.TryGetValue( segment, out DirectoryNode? child )
					&& !pair.RemoteCi.TryGetValue( segment, out child ) ) {
					child = new DirectoryNode( segment );
					node.Children.Add( child );
					pair.Exact[ segment ] = child;
				}
				child.ExistsLocally = true;
				node = child;
			}
		}
	}
}