using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;

namespace HackPDM.Core.Configuration;

/// <summary>Kind of mutation reported by <see cref="ISettingsChangeNotifier"/>.</summary>
public enum SettingsChangeKind
{
	Updated,
	Removed,
	Reloaded,
}

/// <summary>Notification describing setting keys affected by a store write, removal, or reload.</summary>
public sealed record SettingsChangedEvent(
	IReadOnlyList<string> ChangedKeys,
	SettingsChangeKind Kind );

/// <summary>Publishes setting-key mutation notifications after settings persist or reload.</summary>
public interface ISettingsChangeNotifier
{
	event Action<SettingsChangedEvent>? SettingsChanged;
}

/// <summary>Non-generic metadata and lifecycle descriptor for a registered settings section.</summary>
public interface ISettingsSectionDescriptor
{
	string SectionKey { get; }
	Type ValueType { get; }
	JsonTypeInfo TypeInfo { get; }
	object CreateDefaultObject();
	IReadOnlyList<string> ValidateObject( object value );
	object? RecoverCorruptObject( JsonElement rawElement );
}

/// <summary>Typed settings section descriptor carrying defaults, AOT serialization info, validation, and corruption recovery.</summary>
public sealed class SettingsSectionDescriptor<T> : ISettingsSectionDescriptor
	where T : notnull
{
	private readonly Func<T> _createDefault;
	private readonly Func<T, IReadOnlyList<string>>? _validate;
	private readonly Func<JsonElement, T?>? _recoverCorrupt;

	public SettingsSectionDescriptor(
		string sectionKey,
		JsonTypeInfo<T> typeInfo,
		Func<T> createDefault,
		Func<T, IReadOnlyList<string>>? validate = null,
		Func<JsonElement, T?>? recoverCorrupt = null )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( sectionKey );
		ArgumentNullException.ThrowIfNull( typeInfo );
		ArgumentNullException.ThrowIfNull( createDefault );

		this.SectionKey = sectionKey;
		this.TypeInfo = typeInfo;
		this._createDefault = createDefault;
		this._validate = validate;
		this._recoverCorrupt = recoverCorrupt;
	}

	public string SectionKey { get; }
	public Type ValueType => typeof( T );
	public JsonTypeInfo<T> TypeInfo { get; }
	JsonTypeInfo ISettingsSectionDescriptor.TypeInfo => this.TypeInfo;

	public T CreateDefault()
	{
		T value = this._createDefault();
		return value is null
			? throw new InvalidOperationException( $"Settings section '{this.SectionKey}' default factory returned null." )
			: value;
	}

	public IReadOnlyList<string> Validate( T value )
	{
		ArgumentNullException.ThrowIfNull( value );
		return this._validate is null ? [] : ( this._validate( value ) ?? [] );
	}

	public T? RecoverCorrupt( JsonElement rawElement )
	{
		return this._recoverCorrupt is null ? default : this._recoverCorrupt( rawElement );
	}

	object ISettingsSectionDescriptor.CreateDefaultObject()
	{
		return this.CreateDefault();
	}

	IReadOnlyList<string> ISettingsSectionDescriptor.ValidateObject( object value )
	{
		ArgumentNullException.ThrowIfNull( value );
		if( value is not T typed )
			throw new ArgumentException( $"Expected value of type '{typeof( T ).Name}' for settings section '{this.SectionKey}'.", nameof( value ) );
		return this.Validate( typed );
	}

	object? ISettingsSectionDescriptor.RecoverCorruptObject( JsonElement rawElement )
	{
		return this.RecoverCorrupt( rawElement );
	}
}

/// <summary>Registry managing typed settings section schemas, validators, and corruption recoverers.</summary>
public interface ISettingsSchemaRegistry
{
	void Add<T>( SettingsSectionDescriptor<T> descriptor ) where T : notnull;
	void Add( ISettingsSectionDescriptor descriptor );
	void Replace<T>( string sectionKey, SettingsSectionDescriptor<T> replacement ) where T : notnull;
	void Replace( string sectionKey, ISettingsSectionDescriptor replacement );
	bool Remove( string sectionKey );
	bool TryGet( string sectionKey, [MaybeNullWhen( false )] out ISettingsSectionDescriptor descriptor );
	bool TryGet<T>( string sectionKey, [MaybeNullWhen( false )] out SettingsSectionDescriptor<T> descriptor ) where T : notnull;
	IReadOnlyList<ISettingsSectionDescriptor> GetAll();
}

/// <summary>Default thread-safe implementation of <see cref="ISettingsSchemaRegistry"/>.</summary>
public sealed class SettingsSchemaRegistry : ISettingsSchemaRegistry
{
	private readonly Lock _gate = new();
	private readonly Dictionary<string, ISettingsSectionDescriptor> _sections = new( StringComparer.Ordinal );
	private ISettingsSectionDescriptor[] _snapshot = [];

	public void Add<T>( SettingsSectionDescriptor<T> descriptor ) where T : notnull
	{
		this.Add( ( ISettingsSectionDescriptor )descriptor );
	}

	public void Add( ISettingsSectionDescriptor descriptor )
	{
		ArgumentNullException.ThrowIfNull( descriptor );
		ArgumentException.ThrowIfNullOrWhiteSpace( descriptor.SectionKey );

		lock( this._gate ) {
			if( this._sections.ContainsKey( descriptor.SectionKey ) )
				throw new InvalidOperationException( $"Settings section '{descriptor.SectionKey}' is already registered." );

			this._sections[ descriptor.SectionKey ] = descriptor;
			this.RebuildSnapshotLocked();
		}
	}

	public void Replace<T>( string sectionKey, SettingsSectionDescriptor<T> replacement ) where T : notnull
	{
		this.Replace( sectionKey, ( ISettingsSectionDescriptor )replacement );
	}

	public void Replace( string sectionKey, ISettingsSectionDescriptor replacement )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( sectionKey );
		ArgumentNullException.ThrowIfNull( replacement );
		ArgumentException.ThrowIfNullOrWhiteSpace( replacement.SectionKey );

		lock( this._gate ) {
			if( !this._sections.ContainsKey( sectionKey ) )
				throw new InvalidOperationException( $"Settings section '{sectionKey}' is not registered." );

			if( !string.Equals( sectionKey, replacement.SectionKey, StringComparison.Ordinal )
				&& this._sections.ContainsKey( replacement.SectionKey ) ) {
				throw new InvalidOperationException( $"Settings section '{replacement.SectionKey}' is already registered." );
			}

			this._sections.Remove( sectionKey );
			this._sections[ replacement.SectionKey ] = replacement;
			this.RebuildSnapshotLocked();
		}
	}

	public bool Remove( string sectionKey )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( sectionKey );

		lock( this._gate ) {
			if( !this._sections.Remove( sectionKey ) )
				return false;

			this.RebuildSnapshotLocked();
			return true;
		}
	}

	public bool TryGet( string sectionKey, [MaybeNullWhen( false )] out ISettingsSectionDescriptor descriptor )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( sectionKey );
		lock( this._gate )
			return this._sections.TryGetValue( sectionKey, out descriptor );
	}

	public bool TryGet<T>( string sectionKey, [MaybeNullWhen( false )] out SettingsSectionDescriptor<T> descriptor ) where T : notnull
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( sectionKey );
		lock( this._gate ) {
			if( this._sections.TryGetValue( sectionKey, out ISettingsSectionDescriptor? raw )
				&& raw is SettingsSectionDescriptor<T> typed ) {
				descriptor = typed;
				return true;
			}
		}

		descriptor = null;
		return false;
	}

	public IReadOnlyList<ISettingsSectionDescriptor> GetAll()
	{
		return Volatile.Read( ref this._snapshot );
	}

	private void RebuildSnapshotLocked()
	{
		ISettingsSectionDescriptor[] items = [ .. this._sections.Values ];
		Array.Sort( items, static ( a, b ) => StringComparer.Ordinal.Compare( a.SectionKey, b.SectionKey ) );
		Volatile.Write( ref this._snapshot, items );
	}
}