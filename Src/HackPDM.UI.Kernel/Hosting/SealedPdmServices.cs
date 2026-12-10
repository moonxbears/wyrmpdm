using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Application;
using HackPDM.Core.Configuration;
using HackPDM.Core.Contracts;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Core.Queries;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Events;
using HackPDM.Presentation.State;
using HackPDM.Status;
using HackPDM.Storage;

namespace HackPDM.UI.Kernel.Hosting;

/// <summary>
/// Host-sealed composition of Core PDM services and extension registries.
/// Wires Core policy, interception, parser, watcher-noise, and preview-validator pipelines directly
/// into <see cref="PdmWorkflowService"/> and <see cref="PdmReadClient"/>, and bridges lock and watcher
/// transitions into <see cref="PdmEventStream"/>.
/// </summary>
internal sealed class SealedPdmServices : ISealedPdmServices, IDisposable
{
	private readonly Lock _workflowLock = new();
	private readonly Lock _localFilesLock = new();
	private readonly PdmEventStream _eventStream = new();
	private readonly HostOperationReporterProxy _reporterProxy = new();
	private PdmWorkflowService? _workflow;
	private LocalFileWatcher? _localFiles;
	private IEditionServiceProvider? _provider;
	private bool _disposed;

	public SealedPdmServices( SettingsSchemaRegistry settingsSchemas )
	{
		ArgumentNullException.ThrowIfNull( settingsSchemas );

		this.SettingsSchemasRegistry = settingsSchemas;
		this.PolicyEvaluators = new PdmPolicyEvaluatorRegistry();
		this.PolicyGateImpl = new PdmPolicyGate( this.PolicyEvaluators );
		this.CallContextImpl = new PdmCallContextAccessor();
		this.WorkflowInterceptors = new PdmWorkflowInterceptorRegistry();
		this.ReadInterceptors = new PdmReadInterceptorRegistry();
		this.ExtensibleOperationCatalog = new ExtensibleOperationCatalog( CoreOperationCatalog.Instance );
		this.DocumentParsers = new DocumentParserRegistry( registerDefaults: true );
		this.WatcherNoiseFilters = new WatcherNoiseFilterRegistry( registerDefaults: true );
		this.PreviewValidators = new PreviewValidatorRegistry( registerDefaults: true );

		this.OperationLock = new PdmOperationLock();
		this.OperationLock.StateChanged += this.OnOperationLockStateChanged;

		this.Settings = AppSettingsStore.GetOrOpen();
		this.LoginSession = CreateLoginSession( this.Settings );
		this.Session = new DefaultPdmSessionContext( this.OperationLock, this.LoginSession );
		this.Reads = new PdmReadClient(
			queryTree: new QueryTree(),
			queryEntries: new QueryEntryList(),
			queryDetails: new QueryEntryDetails( this.DocumentParsers ),
			querySearch: new QuerySearch(),
			readOnlyGateway: null,
			readInterceptors: this.ReadInterceptors,
			callContextAccessor: this.CallContextImpl );
	}

	public LoginSession LoginSession { get; }
	public IPdmOperationLock OperationLock { get; }
	public IPdmSessionContext Session { get; }
	public IPdmEventStream Events => this._eventStream;
	public ISettingsProvider Settings { get; }
	public IPdmReadClient Reads { get; }
	public ILocalFileWatcher LocalFiles => GetOrCreate( ref this._localFiles, this._localFilesLock, this.CreateLocalFileWatcher );
	public IPdmWorkflowService Workflow => this.GetOrCreateWorkflow();
	public IPdmPolicyGate PolicyGate => this.PolicyGateImpl;
	public IPdmCallContextAccessor CallContext => this.CallContextImpl;
	public IOperationCatalog OperationCatalog => this.ExtensibleOperationCatalog;
	public ISettingsSchemaRegistry SettingsSchemas => this.SettingsSchemasRegistry;
	public bool IsWorkflowCreated => Volatile.Read( ref this._workflow ) is not null;

	internal PdmPolicyEvaluatorRegistry PolicyEvaluators { get; }
	internal PdmPolicyGate PolicyGateImpl { get; }
	internal PdmCallContextAccessor CallContextImpl { get; }
	internal PdmWorkflowInterceptorRegistry WorkflowInterceptors { get; }
	internal PdmReadInterceptorRegistry ReadInterceptors { get; }
	internal ExtensibleOperationCatalog ExtensibleOperationCatalog { get; }
	internal DocumentParserRegistry DocumentParsers { get; }
	internal WatcherNoiseFilterRegistry WatcherNoiseFilters { get; }
	internal PreviewValidatorRegistry PreviewValidators { get; }
	internal SettingsSchemaRegistry SettingsSchemasRegistry { get; }

	internal void AttachProvider( IEditionServiceProvider provider )
	{
		this._provider = provider;
		this._reporterProxy.Attach( () => provider.GetOptional<StatusWindowReporter>() );
	}

	public void DisposeLocalFilesIfCreated()
	{
		LocalFileWatcher? watcher;
		lock( this._localFilesLock ) {
			watcher = this._localFiles;
			this._localFiles = null;
		}
		watcher?.Dispose();
	}

	public void Dispose()
	{
		if( this._disposed ) {
			return;
		}
		this._disposed = true;
		this.OperationLock.StateChanged -= this.OnOperationLockStateChanged;
		this.DisposeLocalFilesIfCreated();
		this._eventStream.Dispose();
	}

	private PdmWorkflowService GetOrCreateWorkflow()
	{
		return GetOrCreate( ref this._workflow, this._workflowLock, this.CreateWorkflow );
	}

	private PdmWorkflowService CreateWorkflow()
	{
		PdmWorkflowService workflow = PdmWorkflowService.Create(
			reporter: this._reporterProxy,
			localFiles: this.LocalFiles,
			operationLock: this.OperationLock,
			sessionContext: this.Session,
			eventStream: this._eventStream,
			policyGate: this.PolicyGateImpl,
			callContextAccessor: this.CallContextImpl,
			workflowInterceptors: this.WorkflowInterceptors,
			previewValidators: this.PreviewValidators,
			documentParsers: this.DocumentParsers );
		workflow.ResumableDownloadChanged += () => {
			if( this._provider is not null ) {
				UiDispatcher.RunOrPost( () => this._provider.GetOptional<StatusDialogViewModel>()?.RefreshResumableDownloadState() );
			}
		};
		return workflow;
	}

	private LocalFileWatcher CreateLocalFileWatcher()
	{
		LocalFileWatcher watcher = new( this.WatcherNoiseFilters );
		watcher.Changed += batch => {
			List<string> paths = new( batch.Count );
			for( int i = 0; i < batch.Count; i++ ) {
				paths.Add( batch[ i ].FullPath );
			}
			this._eventStream.Publish(
				PdmDomainEventKind.VaultFilesChanged,
				changedPaths: paths );
			this.DispatchWatcherBatchToUi( batch );
		};
		watcher.Overflowed += () => {
			this._eventStream.Publish(
				PdmDomainEventKind.VaultWatcherOverflowed,
				message: "Local file watcher overflowed; full refresh triggered." );
			if( this._provider?.GetOptional<FileManagerState>() is { } state ) {
				UiDispatcher.Post( () => state.LocalFilesChanged( ( IReadOnlyList<LocalFileChange>? )null ) );
			}
		};
		return watcher;
	}

	private void DispatchWatcherBatchToUi( IReadOnlyList<LocalFileChange> batch )
	{
		IEditionServiceProvider? sp = this._provider;
		if( sp is null ) {
			return;
		}
		FileManagerState? state = sp.GetOptional<FileManagerState>();
		if( state is null ) {
			return;
		}

		UiDispatcher.Post( async () => {
			try {
				UiEventEnvelope<LocalFileBatchClassifyingEventPayload> envelope = await sp.Events.PublishAsync(
					new LocalFileBatchClassifyingEventPayload( batch, state.SelectedPath ) );
				if( !envelope.IsCancelled ) {
					state.LocalFilesChanged( envelope.Payload.Changes );
				}
			} catch( Exception ex ) {
				HackLogger.Debug( nameof( SealedPdmServices ), $"Watcher batch dispatch failed: {ex.Message}", ex );
				state.LocalFilesChanged( batch );
			}
		} );
	}

	private void OnOperationLockStateChanged()
	{
		if( this._disposed ) {
			return;
		}
		this._eventStream.Publish(
			PdmDomainEventKind.OperationLockChanged,
			operationName: this.OperationLock.ActiveOperation,
			isLocked: this.OperationLock.IsLocked );
	}

	private static LoginSession CreateLoginSession( ISettingsProvider settings )
	{
		LoginSession session = new();
		if( settings is JsonFileSettingsProvider json ) {
			foreach( string error in json.Errors ) {
				session.LogError( ProfileStatusCategory.Settings, error );
			}
			json.ErrorOccurred += error => session.LogError( ProfileStatusCategory.Settings, error );
		}
		return session;
	}

	private static T GetOrCreate<T>( ref T? slot, Lock gate, Func<T> factory ) where T : class
	{
		if( Volatile.Read( ref slot ) is { } existing ) {
			return existing;
		}
		lock( gate ) {
			return slot ??= factory();
		}
	}
}

internal sealed class HostOperationReporterProxy : IOperationReporter
{
	private Func<IOperationReporter?>? _resolve;

	public void Attach( Func<IOperationReporter?> resolve )
	{
		this._resolve = resolve;
	}

	private IOperationReporter? Target => this._resolve?.Invoke();

	public OperationPauseController? PauseController => this.Target?.PauseController;

	public void Log( StatusMessage status, string message )
	{
		this.Target?.Log( status, message );
	}

	public void ShowWindow()
	{
		this.Target?.ShowWindow();
	}

	public CancellationTokenSource BeginOperation()
	{
		return this.Target?.BeginOperation() ?? new CancellationTokenSource();
	}

	public CancellationTokenSource BeginOperation( bool canPause )
	{
		return this.Target?.BeginOperation( canPause ) ?? new CancellationTokenSource();
	}

	public void Cancel()
	{
		this.Target?.Cancel();
	}

	public void SetTotal( int total )
	{
		this.Target?.SetTotal( total );
	}

	public void Advance( int processed, int skipped = 0 )
	{
		this.Target?.Advance( processed, skipped );
	}

	public void SetProcessed( int processed )
	{
		this.Target?.SetProcessed( processed );
	}

	public void RestoreProgress( int total, int processed, int skipped, long downloadedBytes )
	{
		this.Target?.RestoreProgress( total, processed, skipped, downloadedBytes );
	}

	public void AddDownloadedBytes( long bytes )
	{
		this.Target?.AddDownloadedBytes( bytes );
	}

	public void AddUploadedBytes( long bytes )
	{
		this.Target?.AddUploadedBytes( bytes );
	}

	public void BeginDownloadTransfer()
	{
		this.Target?.BeginDownloadTransfer();
	}

	public void EndDownloadTransfer()
	{
		this.Target?.EndDownloadTransfer();
	}

	public void BeginUploadTransfer()
	{
		this.Target?.BeginUploadTransfer();
	}

	public void EndUploadTransfer()
	{
		this.Target?.EndUploadTransfer();
	}

	public void Complete()
	{
		this.Target?.Complete();
	}

	public Task NotifyAsync( string message, string caption = "Status" )
	{
		return this.Target?.NotifyAsync( message, caption ) ?? Task.CompletedTask;
	}
}