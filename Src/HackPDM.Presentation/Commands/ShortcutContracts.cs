using System;
using System.Collections.Generic;

using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Navigation;

namespace HackPDM.Presentation.Commands;

/// <summary>Modifier keys pressed as part of a keyboard shortcut chord.</summary>
[Flags]
public enum KeyModifiers
{
	None = 0,
	Control = 1 << 0,
	Alt = 1 << 1,
	Shift = 1 << 2,
	Meta = 1 << 3,
}

/// <summary>UI-free normalized keyboard shortcut chord (e.g., Ctrl+F, Alt+S, F5).</summary>
public readonly struct KeyChord : IEquatable<KeyChord>
{
	public KeyChord( string key, KeyModifiers modifiers = KeyModifiers.None )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( key );
		this.Key = key.Trim();
		this.Modifiers = modifiers;
	}

	public string Key { get; }
	public KeyModifiers Modifiers { get; }

	public string ToDisplayString()
	{
		List<string> parts = new( 5 );
		if( ( this.Modifiers & KeyModifiers.Control ) != 0 ) {
			parts.Add( "Ctrl" );
		}
		if( ( this.Modifiers & KeyModifiers.Alt ) != 0 ) {
			parts.Add( "Alt" );
		}
		if( ( this.Modifiers & KeyModifiers.Shift ) != 0 ) {
			parts.Add( "Shift" );
		}
		if( ( this.Modifiers & KeyModifiers.Meta ) != 0 ) {
			parts.Add( "Meta" );
		}
		parts.Add( this.Key );
		return string.Join( "+", parts );
	}

	public bool Equals( KeyChord other )
	{
		return this.Modifiers == other.Modifiers
			&& string.Equals( this.Key, other.Key, StringComparison.OrdinalIgnoreCase );
	}

	public override bool Equals( object? obj )
	{
		return obj is KeyChord other && this.Equals( other );
	}

	public override int GetHashCode()
	{
		return HashCode.Combine( this.Modifiers, StringComparer.OrdinalIgnoreCase.GetHashCode( this.Key ?? string.Empty ) );
	}

	public override string ToString()
	{
		return this.ToDisplayString();
	}

	public static bool operator ==( KeyChord left, KeyChord right )
	{
		return left.Equals( right );
	}

	public static bool operator !=( KeyChord left, KeyChord right )
	{
		return !left.Equals( right );
	}
}

/// <summary>Precedence tier for keyboard shortcut resolution: Dialog &gt; Container &gt; Page &gt; Global.</summary>
public enum ShortcutScopeKind
{
	Global = 0,
	Page = 1,
	Container = 2,
	Dialog = 3,
}

/// <summary>Scope describing where a keyboard shortcut is active.</summary>
public readonly record struct ShortcutScope( ShortcutScopeKind Kind, string? TargetId = null )
{
	public static ShortcutScope Global { get; } = new( ShortcutScopeKind.Global );

	public static ShortcutScope Page( NavPageId pageId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( pageId.Value );
		return new ShortcutScope( ShortcutScopeKind.Page, pageId.Value );
	}

	public static ShortcutScope Container( string containerId )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( containerId );
		return new ShortcutScope( ShortcutScopeKind.Container, containerId.Trim() );
	}

	public static ShortcutScope Dialog( string? dialogId = null )
	{
		return new ShortcutScope( ShortcutScopeKind.Dialog, string.IsNullOrWhiteSpace( dialogId ) ? null : dialogId.Trim() );
	}
}

/// <summary>Runtime focus and lock context evaluated when resolving a keyboard shortcut.</summary>
public sealed record ShortcutContext(
	NavPageId? ActivePage,
	string? FocusedContainerId,
	string? ActiveDialogId,
	bool IsUiLocked,
	object? CommandParameter = null );

/// <summary>Declarative keyboard shortcut binding a <see cref="KeyChord"/> and <see cref="ShortcutScope"/> to a command ID.</summary>
public sealed record ShortcutDescriptor(
	string ShortcutId,
	KeyChord Chord,
	ShortcutScope Scope,
	string CommandId,
	Func<ShortcutContext, bool>? CanInvoke = null,
	bool AllowWhileUiLocked = false,
	int Priority = 0 );

/// <summary>Diagnostic reported when multiple active shortcuts bind the same chord in the same scope.</summary>
public sealed record ShortcutDiagnostic(
	string ShortcutId,
	string OwnerModuleId,
	KeyChord Chord,
	ShortcutScope Scope,
	string Severity,
	string Message );

/// <summary>Owner-scoped mutable shortcut registry replacing closed shell shortcut enums and ad-hoc KeyDown switches.</summary>
public interface IShortcutRegistry
{
	void Add( ShortcutDescriptor descriptor, ConflictPolicy policy = ConflictPolicy.ThrowOnDuplicateId );
	void Modify( string shortcutId, Func<ShortcutDescriptor, ShortcutDescriptor> transform, int priority = 0 );
	void Replace( string shortcutId, ShortcutDescriptor replacement, bool strictTarget = true );
	void Remove( string shortcutId );
}

/// <summary>Read-only shortcut lookup and scope-precedence resolver consumed by the shell shortcut router and menu hosts.</summary>
public interface IShortcutReader
{
	event Action? ShortcutsChanged;
	ShortcutDescriptor? GetById( string shortcutId );
	IReadOnlyList<ShortcutDescriptor> GetAll();
	ShortcutDescriptor? Resolve( KeyChord chord, ShortcutContext context );
	IReadOnlyList<ShortcutDiagnostic> GetDiagnostics();
}