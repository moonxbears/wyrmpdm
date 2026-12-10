using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace HackPDM.Tests.Core;

internal sealed record SamplePluginSettings( string Endpoint, int RetryCount );

[JsonSerializable( typeof( SamplePluginSettings ) )]
internal sealed partial class SamplePluginSettingsJsonContext : JsonSerializerContext;

/// <summary>
/// High-signal behavioral tests covering <see cref="DocumentParserRegistry"/>, <see cref="WatcherNoiseFilterRegistry"/>,
/// <see cref="PreviewValidatorRegistry"/>, <see cref="SettingsSchemaRegistry"/>, <see cref="ISettingsChangeNotifier"/>,
/// <see cref="JsonFileSettingsProvider.UnregisterTypeInfoResolver"/>, <see cref="IHackLogSink"/>,
/// and <see cref="PdmDomainEventKind.Custom"/>.
/// </summary>
[Collection( SharedStateCollection.Name )]
public sealed class DocumentParserAndSettingsSchemaTests : IDisposable
{
	private sealed class StubDocumentParser(
		string parserId,
		int priority,
		Func<string, byte[], bool> canHandle ) : IDocumentMetadataParser
	{
		private readonly Func<string, byte[], bool> _canHandle = canHandle;

		public string ParserId { get; } = parserId;
		public int Priority { get; } = priority;

		public bool CanHandle( string filePath, ReadOnlySpan<byte> headerBytes )
		{
			return this._canHandle( filePath, headerBytes.ToArray() );
		}

		public Task<IReadOnlyList<string>> ReadDependenciesAsync( string filePath, CancellationToken ct )
		{
			_ = filePath;
			_ = ct;
			return Task.FromResult<IReadOnlyList<string>>( [] );
		}

		public Task<IReadOnlyDictionary<string, string>> ReadPropertiesAsync( string filePath, CancellationToken ct )
		{
			_ = filePath;
			_ = ct;
			return Task.FromResult<IReadOnlyDictionary<string, string>>( new Dictionary<string, string>() );
		}

		public Task<byte[]?> ExtractPreviewBytesAsync( string filePath, CancellationToken ct )
		{
			_ = filePath;
			_ = ct;
			return Task.FromResult<byte[]?>( null );
		}
	}

	private sealed class StubNoiseFilter( string filterId, int priority, Func<string, bool> isNoise ) : IWatcherNoiseFilter
	{
		private readonly Func<string, bool> _isNoise = isNoise;

		public string FilterId { get; } = filterId;
		public int Priority { get; } = priority;

		public bool IsNoise( string fullPath )
		{
			return this._isNoise( fullPath );
		}
	}

	private sealed class StubPreviewValidator( string validatorId, int priority, Func<byte[], string?> validate ) : IPreviewValidator
	{
		private readonly Func<byte[], string?> _validate = validate;

		public string ValidatorId { get; } = validatorId;
		public int Priority { get; } = priority;

		public string? Validate( ReadOnlySpan<byte> bytes )
		{
			return this._validate( bytes.ToArray() );
		}
	}

	private sealed class RecordingLogSink( string sinkId ) : IHackLogSink
	{
		public string SinkId { get; } = sinkId;
		public ConcurrentQueue<HackLogEntry> Entries { get; } = new();

		public void Write( HackLogEntry entry )
		{
			this.Entries.Enqueue( entry );
		}
	}

	private readonly TempDir _tempDir = new( "doc-settings-tests" );

	public void Dispose()
	{
		this._tempDir.Dispose();
	}

	[Fact]
	public void DocumentParserRegistry_DispatchesByPriority_SupportsMagicBytesOverrideReplaceAndRemove()
	{
		DocumentParserRegistry registry = new( registerDefaults: true );
		Assert.True( registry.TryGet( DocumentParserRegistry.BuiltInSolidWorksParserId, out IDocumentMetadataParser? builtIn ) );
		Assert.Equal( "kernel.parser.solidworks", builtIn.ParserId );
		Assert.Equal( "kernel.parser.solidworks", registry.Resolve( @"C:\vault\part.SLDPRT", [] )?.ParserId );
		Assert.Null( registry.Resolve( @"C:\vault\readme.txt", [] ) );

		// Higher-priority plugin parser intercepts SolidWorks files or magic-header documents ahead of built-in (priority 100).
		StubDocumentParser highPriority = new(
			"plugin.parser.fastSw",
			priority: 10,
			static ( path, header ) => path.EndsWith( ".sldprt", StringComparison.OrdinalIgnoreCase )
				|| ( header.Length >= 4 && header[ 0 ] == 'S' && header[ 1 ] == 'T' && header[ 2 ] == 'E' && header[ 3 ] == 'P' ) );
		registry.Add( highPriority );

		Assert.Equal( "plugin.parser.fastSw", registry.Resolve( @"C:\vault\part.SLDPRT", [] )?.ParserId );
		string stepFile = this._tempDir.WriteBytes( "model.dat", "STEP-HEADER-PAYLOAD"u8.ToArray() );
		Assert.Equal( "plugin.parser.fastSw", registry.Resolve( stepFile )?.ParserId );

		// Duplicate ParserId fails fast.
		Assert.Throws<InvalidOperationException>( () => registry.Add( highPriority ) );

		// Replace built-in parser and remove custom parser cleanly.
		StubDocumentParser replacement = new(
			DocumentParserRegistry.BuiltInSolidWorksParserId,
			priority: 100,
			static ( path, _ ) => path.EndsWith( ".sldasm", StringComparison.OrdinalIgnoreCase ) );
		registry.Replace( DocumentParserRegistry.BuiltInSolidWorksParserId, replacement );
		Assert.True( registry.Remove( "plugin.parser.fastSw" ) );
		Assert.Null( registry.Resolve( @"C:\vault\part.SLDPRT", [] ) );
		Assert.Equal( DocumentParserRegistry.BuiltInSolidWorksParserId, registry.Resolve( @"C:\vault\asm.SLDASM", [] )?.ParserId );

		Assert.True( registry.Remove( DocumentParserRegistry.BuiltInSolidWorksParserId ) );
		Assert.Empty( registry.GetAll() );
	}

	[Fact]
	public void WatcherNoiseFilterRegistry_AndPreviewValidatorRegistry_ComposeBuiltInAndPluginRules()
	{
		WatcherNoiseFilterRegistry noise = new( registerDefaults: true );
		Assert.True( noise.TryGet( WatcherNoiseFilterRegistry.BuiltInNoiseFilterId, out _ ) );
		Assert.True( noise.IsNoise( @"C:\vault\~$gear.sldprt" ) );
		Assert.True( noise.IsNoise( @"C:\vault\scratch.tmp" ) );
		Assert.False( noise.IsNoise( @"C:\vault\gear.bak" ) );

		noise.Add( new StubNoiseFilter(
			"plugin.noise.bak",
			priority: 20,
			static p => p.EndsWith( ".bak", StringComparison.OrdinalIgnoreCase ) ) );
		Assert.True( noise.IsNoise( @"C:\vault\gear.bak" ) );
		Assert.True( noise.Remove( "plugin.noise.bak" ) );
		Assert.False( noise.IsNoise( @"C:\vault\gear.bak" ) );

		PreviewValidatorRegistry previews = new( registerDefaults: true );
		Assert.True( previews.TryGet( PreviewValidatorRegistry.BuiltInImageValidatorId, out _ ) );
		byte[] validPng = [ 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01, 0x02 ];
		Assert.Null( previews.Validate( validPng ) );
		Assert.NotNull( previews.Validate( "not-an-image"u8 ) );

		previews.Add( new StubPreviewValidator(
			"plugin.preview.max8",
			priority: 10,
			static b => b.Length > 8 ? "Exceeds plugin 8-byte cap." : null ) );
		Assert.Equal( "Exceeds plugin 8-byte cap.", previews.Validate( validPng ) );

		previews.Replace(
			"plugin.preview.max8",
			new StubPreviewValidator( "plugin.preview.max8", priority: 10, static _ => null ) );
		Assert.Null( previews.Validate( validPng ) );
		Assert.True( previews.Remove( "plugin.preview.max8" ) );
	}

	[Fact]
	public void SettingsSchemaRegistry_ValidatesDefaultsCorruptionRecoveryReplaceAndRemove()
	{
		SettingsSchemaRegistry registry = new();
		SettingsSectionDescriptor<SamplePluginSettings> desc = new(
			"plugin.sync",
			SamplePluginSettingsJsonContext.Default.SamplePluginSettings,
			static () => new SamplePluginSettings( "https://sync.local", 3 ),
			validate: static s => s.RetryCount < 0 ? [ "RetryCount must be non-negative." ] : [],
			recoverCorrupt: static el => el.ValueKind == JsonValueKind.Object && el.TryGetProperty( "Endpoint", out JsonElement ep ) && ep.ValueKind == JsonValueKind.String
				? new SamplePluginSettings( ep.GetString()!, 1 )
				: new SamplePluginSettings( "https://recovered.local", 0 ) );

		registry.Add( desc );
		Assert.Throws<InvalidOperationException>( () => registry.Add( desc ) );
		Assert.True( registry.TryGet<SamplePluginSettings>( "plugin.sync", out SettingsSectionDescriptor<SamplePluginSettings>? typed ) );
		Assert.Equal( "https://sync.local", typed.CreateDefault().Endpoint );
		Assert.Single( typed.Validate( new SamplePluginSettings( "https://x", -1 ) ) );
		Assert.Empty( typed.Validate( new SamplePluginSettings( "https://x", 2 ) ) );

		Assert.True( registry.TryGet( "plugin.sync", out ISettingsSectionDescriptor? untyped ) );
		Assert.Throws<ArgumentException>( () => untyped.ValidateObject( "wrong-type" ) );

		using JsonDocument corruptDoc = JsonDocument.Parse( "{\"Endpoint\":\"https://partial.local\",\"RetryCount\":\"bad\"}" );
		SamplePluginSettings? recovered = typed.RecoverCorrupt( corruptDoc.RootElement );
		Assert.NotNull( recovered );
		Assert.Equal( "https://partial.local", recovered.Endpoint );
		Assert.Equal( 1, recovered.RetryCount );

		SettingsSectionDescriptor<SamplePluginSettings> updated = new(
			"plugin.sync",
			SamplePluginSettingsJsonContext.Default.SamplePluginSettings,
			static () => new SamplePluginSettings( "https://v2.local", 5 ) );
		registry.Replace( "plugin.sync", updated );
		Assert.True( registry.TryGet<SamplePluginSettings>( "plugin.sync", out SettingsSectionDescriptor<SamplePluginSettings>? afterReplace ) );
		Assert.Equal( 5, afterReplace.CreateDefault().RetryCount );

		Assert.True( registry.Remove( "plugin.sync" ) );
		Assert.False( registry.Remove( "plugin.sync" ) );
		Assert.Empty( registry.GetAll() );
	}

	[Fact]
	public void JsonFileSettingsProvider_EmitsSettingsChangedEvents_AndUnregisterTypeInfoResolverRebuildsCache()
	{
		string filePath = this._tempDir.Combine( "settings.json" );
		JsonFileSettingsProvider provider = new( filePath );
		List<SettingsChangedEvent> events = [];
		( ( ISettingsChangeNotifier )provider ).SettingsChanged += events.Add;

		provider.Set( "Alpha", "1" );
		provider.SetMany( [ new KeyValuePair<string, object?>( "Beta", 2 ), new KeyValuePair<string, object?>( "Gamma", true ) ] );
		provider.Remove( "Alpha" );
		Assert.True( provider.Reload() );

		Assert.Equal( 4, events.Count );
		Assert.Equal( SettingsChangeKind.Updated, events[ 0 ].Kind );
		Assert.Equal( [ "Alpha" ], events[ 0 ].ChangedKeys );
		Assert.Equal( SettingsChangeKind.Updated, events[ 1 ].Kind );
		Assert.Contains( "Beta", events[ 1 ].ChangedKeys );
		Assert.Contains( "Gamma", events[ 1 ].ChangedKeys );
		Assert.Equal( SettingsChangeKind.Removed, events[ 2 ].Kind );
		Assert.Equal( [ "Alpha" ], events[ 2 ].ChangedKeys );
		Assert.Equal( SettingsChangeKind.Reloaded, events[ 3 ].Kind );

		// Register & unregister custom AOT JsonTypeInfo resolver, confirming cached options are rebuilt.
		JsonFileSettingsProvider.RegisterTypeInfoResolver( SamplePluginSettingsJsonContext.Default );
		try {
			SamplePluginSettings sample = new( "https://plugin.local", 4 );
			provider.Set( "plugin.sample", sample );
			SamplePluginSettings? loaded = provider.Get<SamplePluginSettings>( "plugin.sample" );
			Assert.Equal( sample, loaded );

			Assert.True( JsonFileSettingsProvider.UnregisterTypeInfoResolver( SamplePluginSettingsJsonContext.Default ) );
			Assert.False( JsonFileSettingsProvider.UnregisterTypeInfoResolver( SamplePluginSettingsJsonContext.Default ) );

			// After unregistration, serialization rejects the unregistered type and Get returns default.
			Assert.Throws<NotSupportedException>( () => provider.Set( "plugin.sample2", sample ) );
			Assert.Null( provider.Get<SamplePluginSettings>( "plugin.sample" ) );
		} finally {
			_ = JsonFileSettingsProvider.UnregisterTypeInfoResolver( SamplePluginSettingsJsonContext.Default );
		}
	}

	[Fact]
	public async Task HackLogger_DeliversPostRedactionEntriesToRegisteredSinks_AndStopsAfterRemoval()
	{
		string logDir = this._tempDir.SubDir( "logs" );
		RecordingLogSink sink = new( "plugin.sink.telemetry" );
		await HackLogger.FlushAsync();
		HackLogger.Configure( logDir, HackLogLevel.Debug );
		HackLogger.AddSink( sink );

		try {
			Assert.Contains( HackLogger.GetSinks(), static s => s.SinkId == "plugin.sink.telemetry" );
			Assert.Throws<InvalidOperationException>( () => HackLogger.AddSink( sink ) );

			Exception secretEx = new InvalidOperationException( "Failure with pwd=ExceptionSecret77" );
			HackLogger.Error(
				"PluginAudit",
				"Auth failed password=TopSecretSinkPass99 Authorization: Bearer eyJhbGciOiJIUzI1NiJ9",
				secretEx,
				correlationId: "corr-99" );
			await HackLogger.FlushAsync();

			HackLogEntry entry = Assert.Single( sink.Entries, static e => e.Category == "PluginAudit" );
			Assert.Equal( HackLogLevel.Error, entry.Level );
			Assert.Equal( "corr-99", entry.CorrelationId );
			Assert.DoesNotContain( "TopSecretSinkPass99", entry.RedactedMessage, StringComparison.Ordinal );
			Assert.DoesNotContain( "eyJhbGciOiJIUzI1NiJ9", entry.RedactedMessage, StringComparison.Ordinal );
			Assert.Contains( "[REDACTED]", entry.RedactedMessage, StringComparison.Ordinal );
			Assert.NotNull( entry.RedactedException );
			Assert.DoesNotContain( "ExceptionSecret77", entry.RedactedException, StringComparison.Ordinal );
			Assert.DoesNotContain( "TopSecretSinkPass99", entry.FormattedLine, StringComparison.Ordinal );

			Assert.True( HackLogger.RemoveSink( sink.SinkId ) );
			Assert.False( HackLogger.RemoveSink( sink.SinkId ) );
			int countBefore = sink.Entries.Count;
			HackLogger.Info( "PluginAudit", "post-removal-message" );
			await HackLogger.FlushAsync();
			Assert.Equal( countBefore, sink.Entries.Count );
		} finally {
			_ = HackLogger.RemoveSink( sink.SinkId );
			await HackLogger.FlushAsync();
			HackLogger.ResetToDefaults();
		}
	}

	[Fact]
	public async Task PdmEventStream_PublishesAndFiltersCustomDomainEvents()
	{
		using PdmEventStream stream = new();
		PdmDomainEvent skipped = stream.PublishCustom( "plugin.qa.rejected", "{\"entryId\":1}", "Rejected" );
		PdmDomainEvent matched = stream.PublishCustom( "plugin.qa.approved", "{\"entryId\":42}", "Approved" );

		Assert.Equal( PdmDomainEventKind.Custom, matched.Kind );
		Assert.Equal( "plugin.qa.approved", matched.EventType );
		Assert.Equal( "{\"entryId\":42}", matched.PayloadJson );
		Assert.Equal( "Approved", matched.Message );

		IReadOnlyList<PdmDomainEvent> customHistory = stream.GetSince( 0, kind: PdmDomainEventKind.Custom );
		Assert.Equal( [ skipped.Sequence, matched.Sequence ], customHistory.Select( static e => e.Sequence ).ToArray() );

		// Filtered replay + live custom event delivery terminated deterministically via Dispose().
		List<PdmDomainEvent> received = [];
		TaskCompletionSource replayObserved = new( TaskCreationOptions.RunContinuationsAsynchronously );
		PdmEventFilter filter = new(
			Kinds: new HashSet<PdmDomainEventKind> { PdmDomainEventKind.Custom },
			AfterSequence: 0,
			EventType: "plugin.qa.approved" );

		Task consumeTask = Task.Run( async () =>
		{
			await foreach( PdmDomainEvent ev in stream.SubscribeAsync( filter ) ) {
				received.Add( ev );
				if( received.Count == 1 ) {
					replayObserved.TrySetResult();
				} else if( received.Count == 2 ) {
					stream.Dispose();
				}
			}
		} );

		await replayObserved.Task.WaitAsync( TimeSpan.FromSeconds( 5 ) );
		stream.PublishCustom( "plugin.qa.other", "{}", "Ignored" );
		stream.PublishCustom( "plugin.qa.approved", "{\"entryId\":99}", "Approved #2" );
		await consumeTask.WaitAsync( TimeSpan.FromSeconds( 5 ) );

		Assert.Equal( 2, received.Count );
		Assert.All( received, static e => {
			Assert.Equal( PdmDomainEventKind.Custom, e.Kind );
			Assert.Equal( "plugin.qa.approved", e.EventType );
		} );
		Assert.Equal( "{\"entryId\":42}", received[ 0 ].PayloadJson );
		Assert.Equal( "{\"entryId\":99}", received[ 1 ].PayloadJson );
	}
}