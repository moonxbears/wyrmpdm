using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

using HackPDM.Core.Primitives;

namespace HackPDM.Presentation.Configuration;

/// <summary>Four-component vector (e.g., window bounds as x, y, width, height).</summary>
public struct Vector4<T>( T x, T y, T z, T w )
{
	public T x { get; set; } = x;
	public T y { get; set; } = y;
	public T z { get; set; } = z;
	public T w { get; set; } = w;
	public readonly int Length => 4;

	public T this[ int index ]
	{
		readonly get => index switch
		{
			0 => x,
			1 => y,
			2 => z,
			3 => w,
			_ => throw new IndexOutOfRangeException(),
		};
		set => _ = index switch
		{
			0 => x = value,
			1 => y = value,
			2 => z = value,
			3 => w = value,
			_ => throw new IndexOutOfRangeException(),
		};
	}

	public static implicit operator Vector4<T>( (T, T, T, T) v ) => new( v.Item1, v.Item2, v.Item3, v.Item4 );
	public override readonly string ToString() => $"({x}, {y}, {z}, {w})";
}

/// <summary>JSON converter reading/writing <see cref="Vector4{Int32}"/> as "[x,y,z,w]" or object.</summary>
public sealed class Vector4IntJsonConverter : JsonConverter<Vector4<int>>
{
	public override Vector4<int> Read( ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options )
	{
		if( reader.TokenType == JsonTokenType.String )
		{
			if( reader.GetString() is { Length: > 0 } raw )
			{
				ReadOnlySpan<char> span = raw.AsSpan().Trim( "()[] " );
				Span<int> coords = stackalloc int[ 4 ];
				int count = 0;
				foreach( Range part in span.Split( ',' ) )
				{
					ReadOnlySpan<char> partSpan = span[ part ].Trim();
					if( count >= 4 || !int.TryParse( partSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out coords[ count++ ] ) )
					{
						count = 0;
						break;
					}
				}
				if( count == 4 )
					return new( coords[ 0 ], coords[ 1 ], coords[ 2 ], coords[ 3 ] );
			}
			return default;
		}

		if( reader.TokenType == JsonTokenType.StartObject )
		{
			int x = 0, y = 0, z = 0, w = 0;
			while( TryReadIntProperty( ref reader, out string? prop, out int val ) )
			{
				switch( prop?.ToLowerInvariant() )
				{
					case "x": x = val; break;
					case "y": y = val; break;
					case "z": z = val; break;
					case "w": w = val; break;
				}
			}
			return new( x, y, z, w );
		}

		reader.Skip();
		return default;
	}

	internal static bool TryReadIntProperty( ref Utf8JsonReader reader, out string? name, out int value )
	{
		value = 0;
		while( reader.Read() && reader.TokenType != JsonTokenType.EndObject )
		{
			if( reader.TokenType != JsonTokenType.PropertyName )
				continue;
			name = reader.GetString();
			if( !reader.Read() )
				break;
			if( reader.TokenType == JsonTokenType.Number )
				reader.TryGetInt32( out value );
			else
				reader.Skip();
			return true;
		}
		name = null;
		return false;
	}

	public override void Write( Utf8JsonWriter writer, Vector4<int> value, JsonSerializerOptions options )
		=> writer.WriteStringValue( $"({value.x}, {value.y}, {value.z}, {value.w})" );
}

/// <summary>JSON converter reading/writing <see cref="ArgbColor"/> from "#AARRGGBB", named colors, or legacy {A,R,G,B} objects.</summary>
public sealed class ArgbColorJsonConverter : JsonConverter<ArgbColor>
{
	public override ArgbColor Read( ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options )
	{
		if( reader.TokenType == JsonTokenType.String )
		{
			string? raw = reader.GetString();
			return ArgbColor.TryParse( raw, out ArgbColor parsed ) ? parsed
				: ColorNames.TryParse( raw, out uint argb ) ? ArgbColor.FromPacked( argb ) : default;
		}

		if( reader.TokenType == JsonTokenType.StartObject )
		{
			byte a = 255, r = 0, g = 0, b = 0;
			while( Vector4IntJsonConverter.TryReadIntProperty( ref reader, out string? prop, out int rawVal ) )
			{
				byte val = (uint)rawVal <= byte.MaxValue ? (byte)rawVal : (byte)0;
				switch( prop )
				{
					case "A" or "a": a = val; break;
					case "R" or "r": r = val; break;
					case "G" or "g": g = val; break;
					case "B" or "b": b = val; break;
				}
			}
			return new( a, r, g, b );
		}

		reader.Skip();
		return default;
	}

	public override void Write( Utf8JsonWriter writer, ArgbColor value, JsonSerializerOptions options )
		=> writer.WriteStringValue( value.ToString() );
}

internal sealed class WindowKindJsonConverter() : SafeEnumJsonConverter<WindowKind>( WindowKind.Overlapped );

[JsonConverter( typeof( SafeEnumJsonConverter<EntrySortDirection> ) )]
public enum EntrySortDirection
{
	Ascending,
	Descending,
}

[JsonConverter( typeof( WindowKindJsonConverter ) )]
public enum WindowKind
{
	Default = 0,
	CompactOverlay = 1,
	FullScreen = 2,
	Overlapped = 3,
}

[JsonConverter( typeof( SafeEnumJsonConverter<FolderDockSide> ) )]
public enum FolderDockSide { Left, Right }

[JsonConverter( typeof( SafeEnumJsonConverter<DetailsDockPosition> ) )]
public enum DetailsDockPosition { Bottom, Right }

[JsonConverter( typeof( SafeEnumJsonConverter<PreviewDockPlacement> ) )]
public enum PreviewDockPlacement { AfterDetails, BeforeDetails }

[JsonConverter( typeof( SafeEnumJsonConverter<WorkspaceLayoutPreset> ) )]
public enum WorkspaceLayoutPreset { Balanced, RightInspector, RightSidebar, FocusEntries }

/// <summary>Canonical kernel keys for <see cref="WindowSettingsData.PresetWindowConfig"/>.</summary>
public static class WindowPresetKeys
{
	public const string MainWindow = nameof( MainWindow );
	public const string ProfileManager = "ProfileManager";
	public const string HackFileManager = "HackFileManager";
	public const string OdooSettings = nameof( OdooSettings );
	public const string HackSettings = nameof( HackSettings );
	public const string OdooSettingsView = nameof( OdooSettingsView );
	public const string HackSettingsView = nameof( HackSettingsView );
	public const string ConfigSettings = nameof( ConfigSettings );
	public const string NotLoggedIn = nameof( NotLoggedIn );
	public const string MessageBox = nameof( MessageBox );
	public const string StatusDialogView = nameof( StatusDialogView );
	public const string StatusDialogViewMinimal = nameof( StatusDialogViewMinimal );
	public const string SearchOdooView = nameof( SearchOdooView );
	public const string SearchOdooViewMinimal = nameof( SearchOdooViewMinimal );
	public const string ApplicationSettingsView = nameof( ApplicationSettingsView );
	public const string AppSettings = nameof( AppSettings );
}

[Bindable( true )]
public sealed class GroupByField
{
	public string FieldName { get; set => field = value ?? string.Empty; } = string.Empty;
	public EntrySortDirection SortDirection
	{
		get;
		set => field = EnumPresets.ValidOr( value, EntrySortDirection.Ascending );
	} = EntrySortDirection.Ascending;
}

[Bindable( true )]
public sealed class OdooEntryColumn
{
	public int DisplayIndex { get; set; } = -1;
	public string Header { get; set => field = value ?? string.Empty; } = string.Empty;
	public double Width { get; set; } = 100;
	public bool AutoSize { get; set; }
}

[Bindable( true )]
public sealed class OdooEntryColumnID
{
	public string BindingPath { get; set => field = value ?? string.Empty; } = string.Empty;
	public OdooEntryColumn Column { get; set => field = value ?? new(); } = new();
}

[Bindable( true )]
public sealed class OdooEntryColumns
{
	/// <summary>Entry list row height (36px, 14px text).</summary>
	public double RowHeight { get; set; } = 36;
	public double FontSize { get; set; } = 14;
	public bool GroupingEnabled { get; set; } = true;
	public bool GroupCollapsed { get; set; }
	public GroupByField GroupBy { get; set => field = value ?? DefaultGroupBy(); } = DefaultGroupBy();

	public Dictionary<string, OdooEntryColumnID?> Columns { get; set => field = value ?? DefaultColumns(); } = DefaultColumns();

	private static GroupByField DefaultGroupBy()
		=> new() { FieldName = "Status", SortDirection = EntrySortDirection.Ascending };

	private static Dictionary<string, OdooEntryColumnID?> DefaultColumns() => new()
	{
		[ "Name" ] = Column( "Name", 0, "Name", 200, autoSize: true ),
		[ "Type" ] = Column( "Type", 1, "Type", 74 ),
		[ "Size" ] = Column( "Size", 2, "Size", 90 ),
		[ "Status" ] = Column( "Status", 3, "Status", 70 ),
		[ "Checkout" ] = Column( "Checkout", 4, "Checkout", 106 ),
		[ "LocalDate" ] = Column( "LocalDate", 5, "Local Date", 180 ),
		[ "RemoteDate" ] = Column( "RemoteDate", 6, "Remote Date", 180 ),
	};

	private static OdooEntryColumnID Column( string path, int index, string header, double width = 100, bool autoSize = false )
		=> new() { BindingPath = path, Column = new() { DisplayIndex = index, Header = header, Width = width, AutoSize = autoSize } };
}

public sealed class ColorSettingsData
{
	public ArgbColor White { get; set; } = new( 255, 255, 255, 255 );
	public ArgbColor Black { get; set; } = new( 255, 0, 0, 0 );
	public ArgbColor LightGray { get; set; } = new( 255, 211, 211, 211 );
	public ArgbColor Gray { get; set; } = new( 255, 128, 128, 128 );
	public ArgbColor MustardYellow { get; set; } = new( 255, 150, 150, 0 );
	public ArgbColor DarkGray { get; set; } = new( 255, 64, 64, 64 );
	public ArgbColor DarkRed { get; set; } = new( 255, 139, 0, 0 );
	public ArgbColor DarkBlue { get; set; } = new( 255, 0, 0, 139 );
	public ArgbColor DarkOliveGreen { get; set; } = new( 255, 85, 107, 47 );
	public ArgbColor OrangeEntry { get; set; } = ArgbColor.FromPacked( ColorNames.OrangeBlast );
	public ArgbColor BlueEntry { get; set; } = ArgbColor.FromPacked( ColorNames.BluishWater );
}

public sealed class WindowConfigData
{
	public string Title { get; set => field = value ?? "Window"; } = "Window";
	public Vector4<int> PositionAndSize { get; set; } = ( 0, 0, 900, 620 );
	public bool HasSavedPosition { get; set; }
	public bool HasSavedSize { get; set; }
	public bool IsMaximized { get; set; }
	public WindowKind WindowKind
	{
		get;
		set => field = EnumPresets.ValidOr( value, WindowKind.Overlapped );
	} = WindowKind.Overlapped;
}

public sealed class WindowSettingsData
{
	private static readonly Lock PresetRegistryLock = new();
	private static readonly List<Action<Dictionary<string, WindowConfigData>>> AdditionalDefaultPresets = [];

	public static void RegisterDefaultPresets( Action<Dictionary<string, WindowConfigData>> contributor )
	{
		ArgumentNullException.ThrowIfNull( contributor );
		lock( PresetRegistryLock )
			AdditionalDefaultPresets.Add( contributor );
	}

	[JsonPropertyName( "Windows" )]
	public Dictionary<string, WindowConfigData> PresetWindowConfig
	{
		get;
		set => field = SanitizePresets( value );
	} = DefaultPresets();

	private static Dictionary<string, WindowConfigData> SanitizePresets( Dictionary<string, WindowConfigData>? value )
	{
		Dictionary<string, WindowConfigData> defaults = DefaultPresets();
		if( value is null )
			return defaults;

		foreach( string key in value.Where( static kv => kv.Value is null ).Select( static kv => kv.Key ).ToArray() )
			value.Remove( key );
		foreach( var (key, def) in defaults )
			value.TryAdd( key, def );

		foreach( var (key, cfg) in value )
		{
			defaults.TryGetValue( key, out WindowConfigData? fallback );
			if( cfg.PositionAndSize.z <= 0 || cfg.PositionAndSize.w <= 0 )
			{
				int repairedW = cfg.PositionAndSize.z > 0 ? cfg.PositionAndSize.z : ( fallback?.PositionAndSize.z ?? 900 );
				int repairedH = cfg.PositionAndSize.w > 0 ? cfg.PositionAndSize.w : ( fallback?.PositionAndSize.w ?? 620 );
				cfg.PositionAndSize = ( cfg.PositionAndSize.x, cfg.PositionAndSize.y, repairedW, repairedH );
				cfg.HasSavedSize = false;
				cfg.HasSavedPosition = false;
				cfg.IsMaximized = false;
				if( fallback is not null )
					cfg.WindowKind = fallback.WindowKind;
			}
			if( string.IsNullOrWhiteSpace( cfg.Title ) && fallback is not null )
				cfg.Title = fallback.Title;
		}
		return value;
	}

	private static WindowConfigData Preset( string title, int width, int height, bool maximized = false )
		=> new() { Title = title, PositionAndSize = ( 0, 0, width, height ), IsMaximized = maximized };

	private static Dictionary<string, WindowConfigData> DefaultPresets()
	{
		Dictionary<string, WindowConfigData> presets = CreateBasePresets();
		Action<Dictionary<string, WindowConfigData>>[] contributors;
		lock( PresetRegistryLock )
			contributors = [ .. AdditionalDefaultPresets ];
		foreach( Action<Dictionary<string, WindowConfigData>> contributor in contributors )
			contributor( presets );
		return presets;
	}

	private static Dictionary<string, WindowConfigData> CreateBasePresets() => new()
	{
		[ WindowPresetKeys.MainWindow ] = Preset( "HackPDM", 1280, 820 ),
		[ WindowPresetKeys.ProfileManager ] = Preset( "Profile Manager", 1000, 600 ),
		[ WindowPresetKeys.OdooSettings ] = Preset( "Odoo Settings", 660, 560 ),
		[ WindowPresetKeys.OdooSettingsView ] = Preset( "Odoo Settings", 660, 560 ),
		[ WindowPresetKeys.HackSettings ] = Preset( "Hack Settings", 620, 340 ),
		[ WindowPresetKeys.HackSettingsView ] = Preset( "Hack Settings", 620, 340 ),
		[ WindowPresetKeys.ConfigSettings ] = Preset( "Configuration Settings", 1000, 900 ),
		[ WindowPresetKeys.HackFileManager ] = Preset( "Hack File Manager", 1480, 880, maximized: true ),
		[ WindowPresetKeys.NotLoggedIn ] = Preset( "Not Logged In", 900, 560 ),
		[ WindowPresetKeys.MessageBox ] = Preset( "Info", 520, 280 ),
		[ WindowPresetKeys.StatusDialogView ] = Preset( "Status", 1180, 700 ),
		[ WindowPresetKeys.StatusDialogViewMinimal ] = Preset( "Status", 920, 170 ),
		[ WindowPresetKeys.SearchOdooView ] = Preset( "Search Files", 1160, 760 ),
		[ WindowPresetKeys.SearchOdooViewMinimal ] = Preset( "Search Files", 980, 320 ),
		[ WindowPresetKeys.ApplicationSettingsView ] = Preset( "Settings", 1280, 820 ),
		[ WindowPresetKeys.AppSettings ] = Preset( "Settings", 1280, 820 ),
	};
}

/// <summary>Saved docking and pane sizing configuration for the file manager and shell drawers.</summary>
public sealed class WorkspaceLayoutSettings : IJsonOnSerializing
{
	public bool ShowFoldersPane { get; set; } = true;
	public FolderDockSide FoldersDock
	{
		get;
		set => field = EnumPresets.ValidOr( value, FolderDockSide.Left );
	} = FolderDockSide.Left;
	public double FoldersPaneWidth { get; set; } = 278;

	public bool ShowDetailsPane { get; set; } = true;
	public DetailsDockPosition DetailsDock
	{
		get;
		set => field = EnumPresets.ValidOr( value, DetailsDockPosition.Bottom );
	} = DetailsDockPosition.Bottom;
	public double DetailsPaneHeight { get; set; } = 250;
	public double DetailsRightWidth { get; set; } = 460;

	public bool ShowPreviewPane { get; set; } = true;
	public PreviewDockPlacement PreviewPlacement
	{
		get;
		set => field = EnumPresets.ValidOr( value, PreviewDockPlacement.AfterDetails );
	} = PreviewDockPlacement.AfterDetails;
	public double PreviewPaneSize { get; set; } = 264;

	public FolderDockSide SearchDock
	{
		get;
		set => field = EnumPresets.ValidOr( value, FolderDockSide.Right );
	} = FolderDockSide.Right;
	public double SearchDrawerWidth { get; set; } = 460;
	public double StatusDrawerHeight { get; set; } = 280;
	public double StatusTopSplitRatio
	{
		get;
		set => field = ClampSplitRatio( value, 0.6 );
	} = 0.6;
	public double StatusLeftSplitRatio
	{
		get;
		set => field = ClampSplitRatio( value, 0.5 );
	} = 0.5;
	public bool SearchMinimalMode { get; set; }
	public bool StatusMinimalMode { get; set; }

	/// <summary>Preserves edition-specific workspace layout fields across saves.</summary>
	[JsonExtensionData]
	public Dictionary<string, JsonElement>? ExtensionData { get; set; }

	public event Action? Serializing;

	public void FlushExtensions() => Serializing?.Invoke();

	void IJsonOnSerializing.OnSerializing() => FlushExtensions();

	private static double ClampSplitRatio( double value, double fallback )
		=> double.IsFinite( value ) ? Math.Clamp( value, 0.2, 0.8 ) : fallback;

	public void ApplyPreset( WorkspaceLayoutPreset preset )
	{
		switch( preset )
		{
			case WorkspaceLayoutPreset.Balanced or WorkspaceLayoutPreset.RightSidebar:
				ShowFoldersPane = true;
				FoldersDock = preset == WorkspaceLayoutPreset.RightSidebar ? FolderDockSide.Right : FolderDockSide.Left;
				FoldersPaneWidth = 278;
				ShowDetailsPane = true;
				DetailsDock = DetailsDockPosition.Bottom;
				DetailsPaneHeight = 250;
				ShowPreviewPane = true;
				PreviewPlacement = PreviewDockPlacement.AfterDetails;
				PreviewPaneSize = 264;
				break;
			case WorkspaceLayoutPreset.RightInspector:
				( ShowFoldersPane, FoldersDock, FoldersPaneWidth ) = ( true, FolderDockSide.Left, 256 );
				( ShowDetailsPane, DetailsDock, DetailsRightWidth ) = ( true, DetailsDockPosition.Right, 460 );
				( ShowPreviewPane, PreviewPlacement, PreviewPaneSize ) = ( true, PreviewDockPlacement.BeforeDetails, 220 );
				break;
			case WorkspaceLayoutPreset.FocusEntries:
				ShowFoldersPane = false;
				( ShowDetailsPane, DetailsDock, DetailsPaneHeight ) = ( true, DetailsDockPosition.Bottom, 220 );
				ShowPreviewPane = false;
				break;
		}
	}
}

/// <summary>Kernel-safe display options (row spacing and high-contrast text) and layout metric baselines.</summary>
public sealed class DisplaySettings
{
	public const double ComfortableRowExtra = 8;
	public const double MinRowHeight = 20;
	public const double MaxRowHeight = 72;
	public const double DefaultRowHeight = 36;
	public const double MinListFont = 9;
	public const double MaxListFont = 28;
	public const double DefaultListFont = 14;
	public const double DefaultChromeFont = 14;
	public const double MinTreeHeight = 22;
	public const double MaxTreeHeight = 64;
	public const double DefaultTreeHeight = 32;

	public bool HighContrastText { get; set; }
	public bool ComfortableRowSpacing { get; set; }
}

[JsonSourceGenerationOptions(
	PropertyNameCaseInsensitive = true,
	Converters = [ typeof( ArgbColorJsonConverter ), typeof( Vector4IntJsonConverter ) ] )]
[JsonSerializable( typeof( AppUiConfig ) )]
[JsonSerializable( typeof( WindowSettingsData ) )]
[JsonSerializable( typeof( WindowConfigData ) )]
[JsonSerializable( typeof( ColorSettingsData ) )]
[JsonSerializable( typeof( OdooEntryColumns ) )]
[JsonSerializable( typeof( OdooEntryColumnID ) )]
[JsonSerializable( typeof( OdooEntryColumn ) )]
[JsonSerializable( typeof( GroupByField ) )]
[JsonSerializable( typeof( WorkspaceLayoutSettings ) )]
[JsonSerializable( typeof( DisplaySettings ) )]
[JsonSerializable( typeof( Dictionary<string, JsonElement> ) )]
public sealed partial class AppUiConfigJsonContext : JsonSerializerContext;

/// <summary>Unified UI settings section persisted inside <c>settings.json</c> under <c>UiConfig</c>.</summary>
public sealed class AppUiConfig : IJsonOnSerializing
{
	public static JsonSerializerOptions JsonOptions => AppUiConfigJsonContext.Default.Options;

	[JsonIgnore]
	public bool IsLoadedFromFile { get; set; }

	[JsonPropertyName( "WindowSettings" )]
	public WindowSettingsData Win { get; set => field = value ?? new(); } = new();

	[JsonPropertyName( "OdooEntryColors" )]
	public ColorSettingsData EColors { get; set => field = value ?? new(); } = new();

	[JsonPropertyName( "ColumnSettings" )]
	public OdooEntryColumns ColumnsSettings { get; set => field = value ?? new(); } = new();

	[JsonPropertyName( nameof( WorkspaceLayout ) )]
	public WorkspaceLayoutSettings WorkspaceLayout { get; set => field = value ?? new(); } = new();

	[JsonPropertyName( nameof( Display ) )]
	public DisplaySettings Display { get; set => field = value ?? new(); } = new();

	/// <summary>
	/// Preserves edition-specific sections (such as visual appearance, typography, or optional modules)
	/// byte-for-byte when reading and saving a shared settings.json.
	/// </summary>
	[JsonExtensionData]
	public Dictionary<string, JsonElement>? ExtensionData { get; set; }

	public event Action? Serializing;

	public void FlushExtensions()
	{
		Serializing?.Invoke();
		WorkspaceLayout.FlushExtensions();
	}

	void IJsonOnSerializing.OnSerializing() => FlushExtensions();

	public T GetExtensionSection<T>( string key, JsonTypeInfo<T> typeInfo ) where T : class, new()
	{
		if( ExtensionData is null || !ExtensionData.TryGetValue( key, out JsonElement el ) || el.ValueKind != JsonValueKind.Object )
			return new T();
		try
		{
			return JsonSerializer.Deserialize( el, typeInfo ) ?? new T();
		}
		catch( Exception ex ) when( ex is JsonException or NotSupportedException )
		{
			return new T();
		}
	}

	public void SetExtensionSection<T>( string key, T value, JsonTypeInfo<T> typeInfo ) where T : class
	{
		ArgumentException.ThrowIfNullOrEmpty( key );
		ArgumentNullException.ThrowIfNull( value );
		ArgumentNullException.ThrowIfNull( typeInfo );
		( ExtensionData ??= new( StringComparer.Ordinal ) )[ key ] = JsonSerializer.SerializeToElement( value, typeInfo );
	}
}
