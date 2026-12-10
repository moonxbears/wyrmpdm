using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Application;
using HackPDM.Core.Services;
using HackPDM.Presentation.Navigation;

namespace HackPDM.Presentation.Events;

/// <summary>Cancellable pre-action UI event envelope.</summary>
public interface ICancellableEvent<out TPayload>
{
	TPayload Payload { get; }
	bool IsCancelled { get; }
	string? CancelReason { get; }
	void Cancel( string? reason = null );
}

/// <summary>Mutable dispatch envelope supporting payload transformation and cancellation veto across subscribers.</summary>
public sealed class UiEventEnvelope<TPayload>( TPayload payload ) : ICancellableEvent<TPayload>
{
	public TPayload Payload { get; private set; } = payload;
	public bool IsCancelled { get; private set; }
	public string? CancelReason { get; private set; }

	public void UpdatePayload( TPayload updatedPayload )
	{
		ArgumentNullException.ThrowIfNull( updatedPayload );
		this.Payload = updatedPayload;
	}

	public void Cancel( string? reason = null )
	{
		this.IsCancelled = true;
		if( !string.IsNullOrWhiteSpace( reason ) ) {
			this.CancelReason = reason.Trim();
		}
	}
}

/// <summary>Priority-ordered, owner-scoped UI event bus supporting synchronous and asynchronous interception.</summary>
public interface IUiEventBus
{
	IDisposable Subscribe<TPayload>(
		string subscriberId,
		Func<UiEventEnvelope<TPayload>, CancellationToken, ValueTask> handler,
		int priority = 0,
		bool invokeWhenCancelled = false );

	IDisposable Subscribe<TPayload>(
		string subscriberId,
		Action<UiEventEnvelope<TPayload>> handler,
		int priority = 0,
		bool invokeWhenCancelled = false );

	bool Unsubscribe( string subscriberId );

	Task<UiEventEnvelope<TPayload>> PublishAsync<TPayload>( TPayload payload, CancellationToken ct = default );
}

/// <summary>Cancellable event raised before the shell navigates between pages.</summary>
public sealed record NavigatingEventPayload( NavPageId? FromPage, NavPageId ToPage );

/// <summary>Notification raised after the shell completes navigation to a page.</summary>
public sealed record NavigatedEventPayload( NavPageId? FromPage, NavPageId ToPage );

/// <summary>Cancellable event raised when a tracked window is closing.</summary>
public sealed record WindowClosingEventPayload( string PresetKey, string? WindowTypeName );

/// <summary>Cancellable event raised before File Manager entry selection changes.</summary>
public sealed record SelectionChangingEventPayload(
	string? FolderPath,
	IReadOnlyList<EntryRow> PreviousSelection,
	IReadOnlyList<EntryRow> ProposedSelection );

/// <summary>Notification raised after File Manager entry selection changes.</summary>
public sealed record SelectionChangedEventPayload(
	string? FolderPath,
	IReadOnlyList<EntryRow> SelectedEntries );

/// <summary>Cancellable event raised before a local watcher batch is classified for UI updates.</summary>
public sealed record LocalFileBatchClassifyingEventPayload(
	IReadOnlyList<LocalFileChange> Changes,
	string? ActiveFolder );

/// <summary>Cancellable event raised before locating a folder or file inside the File Manager.</summary>
public sealed record LocateRequestEventPayload(
	IReadOnlyList<string> Segments,
	string? FileName,
	bool NotifyOnFailure );

/// <summary>Notification raised when runtime theme resources or brush caches are invalidated.</summary>
public sealed record ThemeResourcesInvalidatedEventPayload( string Reason );