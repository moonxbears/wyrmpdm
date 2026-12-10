using System.Threading;

using HackPDM.Presentation.Contracts;

namespace HackPDM.Presentation.Navigation;

/// <summary>Horizontal slide direction when switching between settings sections.</summary>
public enum SettingsSlideDirection
{
	None,
	Left,
	Right,
}

/// <summary>Pure-C# rules for ordering, resolving, and animating settings sections.</summary>
public static class SettingsSectionNavigationRules
{
	public static string? NormalizeSectionKey( string? sectionKey )
	{
		if( string.IsNullOrWhiteSpace( sectionKey ) )
			return null;
		return sectionKey.Trim();
	}

	public static IReadOnlyList<SettingsSectionContribution> OrderSections(
		IEnumerable<SettingsSectionContribution> contributions )
	{
		ArgumentNullException.ThrowIfNull( contributions );
		List<SettingsSectionContribution> ordered = [];
		HashSet<string> seenKeys = new( StringComparer.OrdinalIgnoreCase );
		foreach( SettingsSectionContribution item in contributions.OrderBy( static c => c.Order ) )
		{
			string? key = NormalizeSectionKey( item.SectionKey );
			if( key is null || !seenKeys.Add( key ) )
				continue;
			ordered.Add( item );
		}
		return ordered;
	}

	public static int FindSectionIndex(
		IReadOnlyList<SettingsSectionContribution> sections,
		string? sectionKey )
	{
		ArgumentNullException.ThrowIfNull( sections );
		string? normalized = NormalizeSectionKey( sectionKey );
		if( normalized is null )
			return -1;
		for( int i = 0; i < sections.Count; i++ )
		{
			string? candidate = NormalizeSectionKey( sections[ i ].SectionKey );
			if( candidate is not null && string.Equals( candidate, normalized, StringComparison.OrdinalIgnoreCase ) )
				return i;
		}
		return -1;
	}

	public static int ResolveTargetSectionIndex(
		IReadOnlyList<SettingsSectionContribution> sections,
		string? requestedKey,
		int currentSelectedIndex )
	{
		ArgumentNullException.ThrowIfNull( sections );
		if( sections.Count == 0 )
			return -1;

		string? normalized = NormalizeSectionKey( requestedKey );
		if( normalized is not null )
		{
			int matched = FindSectionIndex( sections, normalized );
			return matched >= 0 ? matched : 0;
		}

		return currentSelectedIndex >= 0 && currentSelectedIndex < sections.Count
			? currentSelectedIndex
			: 0;
	}

	public static SettingsSlideDirection ComputeSlideDirection( int currentIndex, int targetIndex )
	{
		if( currentIndex < 0 || targetIndex < 0 || currentIndex == targetIndex )
			return SettingsSlideDirection.None;
		return targetIndex > currentIndex
			? SettingsSlideDirection.Left
			: SettingsSlideDirection.Right;
	}

	public static bool ShouldNavigateFrame( Type? currentFramePageType, Type? targetPageType )
		=> targetPageType is not null && currentFramePageType != targetPageType;
}

/// <summary>Thread-safe pending section request queue shared between shell navigation and the settings view.</summary>
public sealed class SettingsSectionNavigationState
{
	private string? _pendingSection;

	public bool HasPendingSection => Volatile.Read( ref _pendingSection ) is not null;

	public string? PeekPendingSection() => Volatile.Read( ref _pendingSection );

	public bool RequestSection( string? sectionKey )
	{
		string? normalized = SettingsSectionNavigationRules.NormalizeSectionKey( sectionKey );
		if( normalized is null )
			return false;
		Interlocked.Exchange( ref _pendingSection, normalized );
		return true;
	}

	public string? ConsumePendingSection() => Interlocked.Exchange( ref _pendingSection, null );

	public void ClearPendingSection() => Interlocked.Exchange( ref _pendingSection, null );
}

/// <summary>Queues a target settings section and navigates the shell to the settings page.</summary>
public sealed class SettingsSectionNavigator : ISettingsNavigationService
{
	private readonly INavigationService _navigation;
	private readonly SettingsSectionNavigationState _state;

	public SettingsSectionNavigator( INavigationService navigation, SettingsSectionNavigationState state )
	{
		ArgumentNullException.ThrowIfNull( navigation );
		ArgumentNullException.ThrowIfNull( state );
		_navigation = navigation;
		_state = state;
	}

	public void OpenSettingsSection( string sectionKey )
	{
		_state.RequestSection( sectionKey );
		_navigation.NavigateTo( NavPageId.Settings );
	}
}
