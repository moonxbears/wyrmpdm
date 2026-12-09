namespace HackPDM.Presentation.Contracts;

public sealed record WindowPresetRegistration(
	string Key,
	string DefaultTitle,
	int DefaultWidth,
	int DefaultHeight,
	int MinWidth,
	int MinHeight,
	bool DefaultMaximized = false,
	int? LinuxMinHeight = null,
	Type? AssociatedPageType = null );

public interface IWindowPresetRegistry
{
	void Register( WindowPresetRegistration preset );
}

public interface IWindowPresetProvider
{
	bool TryGetDefault( string key, out WindowPresetRegistration preset );
	string ResolveKeyForPage( Type pageType );
	(int MinWidth, int MinHeight) ResolveMinDimensions( string key, bool isWindows );
	IReadOnlyCollection<WindowPresetRegistration> AllDefaults { get; }
}
