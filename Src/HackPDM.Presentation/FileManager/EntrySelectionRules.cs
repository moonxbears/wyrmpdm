namespace HackPDM.Presentation.FileManager;

/// <summary>Pure-C# row selection planning and equality helpers for entry tables.</summary>
public static class EntrySelectionRules
{
	public static (List<T> Target, int NextAnchor) ComputeExtendedSelection<T>(
		IList<T> items,
		IList<T> currentSelected,
		int anchorIndex,
		int clickedIndex,
		T clickedItem,
		bool ctrl,
		bool shift,
		ISet<T>? justAddedByControl = null ) where T : notnull
	{
		ArgumentNullException.ThrowIfNull( items );
		ArgumentNullException.ThrowIfNull( currentSelected );
		if( shift )
		{
			int anchor = anchorIndex >= 0 && anchorIndex < items.Count ? anchorIndex : clickedIndex;
			int start = Math.Max( 0, Math.Min( anchor, clickedIndex ) );
			int end = Math.Min( items.Count - 1, Math.Max( anchor, clickedIndex ) );

			List<T> target = [];
			HashSet<T> seen = [];
			if( ctrl )
			{
				for( int i = 0; i < currentSelected.Count; i++ )
				{
					if( currentSelected[ i ] is { } selectedItem && seen.Add( selectedItem ) )
						target.Add( selectedItem );
				}
			}
			for( int i = start; i <= end; i++ )
			{
				if( items[ i ] is { } rowItem && seen.Add( rowItem ) )
					target.Add( rowItem );
			}
			return (target, anchor);
		}

		if( ctrl )
		{
			(List<T> toggled, _, _) = ComputeToggleSelection( currentSelected, clickedItem, justAddedByControl?.Contains( clickedItem ) == true );
			return (toggled, clickedIndex);
		}

		return ([ clickedItem ], clickedIndex);
	}

	public static (List<T> Target, bool Changed, bool WasSelectedBeforePress) ComputeToggleSelection<T>(
		IList<T> currentSelected,
		T item,
		bool wasJustAddedByControl = false ) where T : notnull
	{
		ArgumentNullException.ThrowIfNull( currentSelected );
		bool currentlySelected = false;
		for( int i = 0; i < currentSelected.Count; i++ )
		{
			if( ItemEquals( currentSelected[ i ], item ) )
			{
				currentlySelected = true;
				break;
			}
		}

		bool wasSelectedBeforePress = currentlySelected && !wasJustAddedByControl;
		List<T> target = new( currentSelected.Count + 1 );
		bool changed = false;

		for( int i = 0; i < currentSelected.Count; i++ )
		{
			T existing = currentSelected[ i ];
			if( wasSelectedBeforePress && ItemEquals( existing, item ) )
				changed = true;
			else
				target.Add( existing );
		}

		if( !wasSelectedBeforePress && !currentlySelected )
		{
			target.Add( item );
			changed = true;
		}

		return (target, changed, wasSelectedBeforePress);
	}

	public static bool SelectionMatches<T>( IList<T> currentSelected, IList<T> expected ) where T : notnull
	{
		ArgumentNullException.ThrowIfNull( currentSelected );
		ArgumentNullException.ThrowIfNull( expected );
		if( currentSelected.Count != expected.Count )
			return false;
		if( expected.Count == 0 )
			return true;
		if( expected.Count == 1 )
			return ItemEquals( currentSelected[ 0 ], expected[ 0 ] );

		int nullCount = 0;
		Dictionary<T, int> counts = new( currentSelected.Count );
		for( int i = 0; i < currentSelected.Count; i++ )
		{
			if( currentSelected[ i ] is not { } item )
				nullCount++;
			else
				counts[ item ] = counts.TryGetValue( item, out int count ) ? count + 1 : 1;
		}
		for( int i = 0; i < expected.Count; i++ )
		{
			if( expected[ i ] is not { } item )
			{
				if( --nullCount < 0 )
					return false;
				continue;
			}
			if( !counts.TryGetValue( item, out int remaining ) || remaining == 0 )
				return false;
			counts[ item ] = remaining - 1;
		}
		return true;
	}

	private static bool ItemEquals<T>( T? left, T? right )
		=> EqualityComparer<T>.Default.Equals( left, right );
}