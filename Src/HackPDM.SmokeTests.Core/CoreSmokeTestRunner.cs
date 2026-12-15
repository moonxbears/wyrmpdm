using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Controls;
using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Primitives;
using HackPDM.Core.Services;
using HackPDM.Core.SolidWorks;
using HackPDM.Dialogs;
using HackPDM.FileManager;
using HackPDM.Infrastructure;
using HackPDM.Login;
using HackPDM.Presentation.Configuration;
using HackPDM.Presentation.Contracts;
using HackPDM.Presentation.Imaging;
using HackPDM.Presentation.Navigation;
using HackPDM.Presentation.State;
using HackPDM.Search;
using HackPDM.Settings;
using HackPDM.Shell;
using HackPDM.Status;
using HackPDM.UI.Kernel.Hosting;
using HackPDM.Windowing;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace HackPDM.SmokeTests.Core;

internal sealed record SmokeStepResult( string Name, bool Passed, long DurationMs, long MaxUiStallMs, string Detail );

internal sealed record SmokeReport(
	bool passed, int exitCode, long totalMs, List<SmokeStepResult> steps, List<string> unhandledExceptions );

[JsonSourceGenerationOptions( WriteIndented = true )]
[JsonSerializable( typeof( SmokeReport ) )]
internal sealed partial class SmokeJsonContext : JsonSerializerContext;

public interface ICoreSmokeExtension
{
	IReadOnlyList<(string Name, Func<CoreSmokeContext, Task<string>> Run)> GetExtraSteps();
	Task<string> CaptureAccessibilityShotsAsync( CoreSmokeContext ctx, HackFileManagerView page );
	Task CaptureExtraVisualsAsync( CoreSmokeContext ctx, List<string> saved );
	bool ShouldSkipVisualCapture( out string reason );
}

public sealed class CoreSmokeBootstrap( ICoreSmokeExtension? extension = null ) : ISmokeTestBootstrap
{
	public bool IsEnabled => CoreSmokeTestRunner.IsEnabled;
	public void Start() => CoreSmokeTestRunner.Start( extension );
}

public sealed class CoreSmokeContext
{
	public IEditionServiceProvider Services => HackAppHost.Services;
	public HackFileManagerView? Page { get; set; }
	public FolderRowSnapshot? Directory { get; set; }

	public FrameworkElement WindowRoot => (FrameworkElement)HackApp.Window!.Content!;
	public HomeView? Home => HackApp.HomePage;
	public Frame ActiveFrame
		=> Home?.ContentFrame ?? throw new InvalidOperationException( "home page has no content frame" );

	public static void Require( bool condition, string message )
		=> CoreSmokeTestRunner.Require( condition, message );

	public static string? Env( string name ) => CoreSmokeTestRunner.Env( name );
	public static string Env( string name, string fallback ) => CoreSmokeTestRunner.Env( name, fallback );
	public static bool EnvBool( string name ) => CoreSmokeTestRunner.EnvBool( name );
	public static int EnvInt( string name, int fallback ) => CoreSmokeTestRunner.EnvInt( name, fallback );

	public Task<TPage> NavigateToAsync<TPage>(
		NavPageId menu, string what, Func<TPage, bool>? ready = null ) where TPage : FrameworkElement
		=> CoreSmokeTestRunner.NavigateToAsync( menu, what, ready );

	public Task<string> NavigateAndSnapAsync<TPage>(
		NavPageId menu, string tag, int delayMs = 0,
		Action<TPage>? prepare = null, Func<TPage, bool>? ready = null, bool wholeWindow = false ) where TPage : FrameworkElement
		=> CoreSmokeTestRunner.NavigateAndSnapAsync( menu, tag, delayMs, prepare, ready, wholeWindow );

	public Task SnapToAsync( List<string> saved, UIElement el, string tag, int delayMs = 200 )
		=> CoreSmokeTestRunner.SnapToAsync( saved, el, tag, delayMs );

	public Task<string> SaveScreenshotAsync( UIElement element, string? suffix = null, int delayMs = 0 )
		=> CoreSmokeTestRunner.SaveScreenshotAsync( element, suffix, delayMs );

	public Task WaitUntil( Func<bool> condition, string what, Func<string>? detail = null )
		=> CoreSmokeTestRunner.WaitUntil( condition, what, detail );

	public Task WaitStable( Func<int> value, int quietMs = 750 )
		=> CoreSmokeTestRunner.WaitStable( value, quietMs );

	public IEnumerable<FolderRowSnapshot> AllTreeNodes( FolderTreeViewport tree ) => CoreSmokeTestRunner.AllTreeNodes( tree );

	public Task WaitUntilLocatedAsync( string fileName, string what )
		=> CoreSmokeTestRunner.WaitUntilLocatedAsync( fileName, what );
}

/// <summary>
/// Kernel end-to-end smoke test against a live Odoo server (HACKPDM_SMOKE_TEST=1).
/// Walks login, file manager, directory tree, entries, history, context retention, live watcher,
/// PDM write ops, and Kernel visuals; Full edition appends Graph/Theme/PiP/A11y/FileTypes checks.
/// </summary>
internal static class CoreSmokeTestRunner
{
	private static readonly Lock _reportLock = new();
	private static readonly List<SmokeStepResult> _steps = [];
	private static readonly List<string> _unhandled = [];
	private static readonly Stopwatch _total = new();
	private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds( 60 );
	private static ICoreSmokeExtension? _extension;
	private static long _maxUiStallMs;
	private static int _finished;
	private static bool _stoppedEarly;

	public static bool IsEnabled => EnvBool( "HACKPDM_SMOKE_TEST" );
	private static bool IsPerfOnly => EnvBool( "HACKPDM_SMOKE_PERF" );
	private static FrameworkElement WindowRoot => (FrameworkElement)HackApp.Window!.Content!;
	private static HomeView? Home => HackApp.HomePage;
	private static Frame ActiveFrame
		=> Home?.ContentFrame ?? throw new InvalidOperationException( "home page has no content frame" );

	internal static string? Env( string name ) => Environment.GetEnvironmentVariable( name );
	internal static string Env( string name, string fallback ) => Env( name ) is { Length: > 0 } v ? v : fallback;
	internal static bool EnvBool( string name ) => Env( name ) is "1" or "true" or "TRUE" or "True";
	internal static int EnvInt( string name, int fallback ) => int.TryParse( Env( name ), out int v ) ? v : fallback;

	internal static void Require( bool condition, string message )
	{
		if( !condition )
			throw new InvalidOperationException( message );
	}

	private static void RecordUnhandled( string message )
	{
		lock( _reportLock )
			_unhandled.Add( message );
	}

	private static bool HasUnhandled()
	{
		lock( _reportLock )
			return _unhandled.Count > 0;
	}

	private static void FailUnhandled( string source, string? detail )
	{
		RecordUnhandled( detail ?? "unknown" );
		Log( $"UNHANDLED ({source}): {detail}" );
		Finish( 1 );
	}

	public static void Start( ICoreSmokeExtension? extension = null )
	{
		_extension = extension;
		_total.Start();
		Log( "smoke test enabled" );
		Trace.Listeners.Add( new ConsoleTraceListener( useErrorStream: true ) );

		Application.Current.UnhandledException += ( _, e ) =>
		{
			e.Handled = true;
			FailUnhandled( "UI", e.Exception?.ToString() ?? e.Message );
		};
		AppDomain.CurrentDomain.UnhandledException += ( _, e )
			=> FailUnhandled( "domain", e.ExceptionObject?.ToString() );

		int timeout = EnvInt( "HACKPDM_SMOKE_TIMEOUT", 240 );
		_ = Task.Run( async () =>
		{
			await Task.Delay( TimeSpan.FromSeconds( timeout ) );
			Log( $"overall timeout of {timeout}s reached" );
			Finish( 2 );
		} );

		StartUiStallProbe();
		UiDispatcher.Post( () => _ = RunSmokeEntryAsync() );
	}

	private static async Task RunSmokeEntryAsync()
	{
		int code = 1;
		try
		{
			code = await RunAsync() || _stoppedEarly ? 0 : 1;
			await Task.Delay( 1000 );
		}
		catch( Exception ex )
		{
			RecordUnhandled( ex.ToString() );
			Log( $"runner crashed: {ex}" );
			code = 1;
		}
		Finish( HasUnhandled() ? 1 : code );
	}

	private static async Task<bool> RunAsync()
	{
		CoreSmokeContext ctx = new();
		bool coreOk = await RunStepsAsync(
			( "configure", () => ConfigureStepAsync( ctx ) ),
			( "login", () => LoginStepAsync( ctx ) ),
			( "navigate to file manager", () => NavigateFileManagerStepAsync( ctx ) ),
			( "load directory tree", () => LoadDirectoryTreeStepAsync( ctx ) ),
			( "open directory (entries)", () => OpenDirectoryStepAsync( ctx ) ) );
		if( !coreOk )
			return false;

		if( IsPerfOnly )
		{
			if( await Step( "entries list responsiveness", () => EntriesResponsivenessStepAsync( ctx, ctx.Page!, ctx.Directory!.Value ) ) )
				_stoppedEarly = true;
			return false;
		}

		List<(string Name, Func<Task<string>> Run)> remaining =
		[
			( "select entry (history)", () => SelectEntryHistoryStepAsync( ctx ) ),
			( "leave and come back (context kept)", () => RevisitContextStepAsync( ctx ) ),
			( "live file changes (one row, tree badge)", () => LiveFileChangesStepAsync( ctx ) ),
			( "pdm write ops (commit, checkout, get-latest, delete)", () => PdmWriteOperationsStepAsync( ctx.Page! ) ),
		];

		if( _extension is not null )
		{
			foreach( var (name, run) in _extension.GetExtraSteps() )
				remaining.Add( ( name, () => run( ctx ) ) );
		}

		remaining.Add( ( "capture affected visuals", () => CaptureAffectedVisualsAsync( ctx ) ) );
		return await RunStepsAsync( [ .. remaining ] );
	}

	private static async Task<bool> RunStepsAsync( params (string Name, Func<Task<string>> Run)[] steps )
	{
		foreach( var (name, run) in steps )
			if( !await Step( name, run ) )
				return false;
		return true;
	}

	private static async Task<string> ConfigureStepAsync( CoreSmokeContext ctx )
	{
		var odoo = OdooDefaults.Instance;
		string address = Env( "HACKPDM_ODOO_ADDRESS", "localhost" );
		string port = Env( "HACKPDM_ODOO_PORT", "8069" );
		string db = Env( "HACKPDM_ODOO_DB" ) ?? throw new InvalidOperationException( "HACKPDM_ODOO_DB is not set" );
		odoo.OdooAddress = address;
		odoo.OdooPort = port;
		odoo.OdooUrl = $"http://{address}:{port}";
		odoo.OdooDb = db;
		odoo.OdooId = 0;
		odoo.OdooUser = Env( "HACKPDM_ODOO_USER", "admin" );
		odoo.OdooPass = Env( "HACKPDM_ODOO_PASSWORD", "admin" );

		if( Env( "HACKPDM_SMOKE_GROUPING" ) is ( "0" or "1" ) and var grp )
			ctx.Services.GetRequired<IUiConfigStore>().GlobalData.ColumnsSettings.GroupingEnabled = grp == "1";

		string pwa = Env( "HACKPDM_SMOKE_PWA", Path.Combine( Path.GetTempPath(), $"hackpdm-smoke-{Guid.NewGuid():N}" ) );
		Directory.CreateDirectory( pwa );
		HackDefaults.Instance.PwaPathAbsolute = pwa;

		await WaitUntil( () => Home?.ContentFrame.Content is ProfileManagerView { IsLoaded: true },
			"initial ProfileManagerView loaded" );
		foreach( Func<object> init in (Func<object>[])[
			() => ctx.Services.GetRequired<StatusDialogViewModel>(),
			() => ctx.Services.Pdm.LocalFiles,
			() => ctx.Services.Pdm.Workflow,
			() => ctx.Services.GetRequired<SearchOdooViewModel>(),
		] )
		{
			await UiDispatcher.YieldSliceAsync();
			_ = init();
		}
		await UiDispatcher.YieldSliceAsync();
		return $"{odoo.OdooUrl} db={db} user={odoo.OdooUser} pwa={pwa}";
	}

	private static async Task<string> LoginStepAsync( CoreSmokeContext ctx )
	{
		var existing = ( Home?.ContentFrame.Content as ProfileManagerView )?.ViewModel;
		using ProfileManagerViewModel? owned = existing is null ? KernelModule.CreateProfileManager( ctx.Services ) : null;
		ProfileManagerViewModel pm = existing ?? owned!;

		pm.IsLoggedIn = await pm.AbleToLoginAsync();
		string reasons = string.Join( "; ", pm.OStatus.Select( s => s.Message ) );
		Require( pm.IsLoggedIn,
			$"login rejected: {( reasons.Length > 0 ? reasons : "no status" )}; login: {OdooDefaults.Instance.LoginError}" );
		var odoo = OdooDefaults.Instance;
		return $"uid={odoo.OdooId} node={odoo.MyNode?.name} root={odoo.HpDirectoryRoot?.name}";
	}

	private static async Task<string> NavigateFileManagerStepAsync( CoreSmokeContext ctx )
	{
		ctx.Page = await NavigateToAsync<HackFileManagerView>(
			NavPageId.FileManager, "HackFileManager page loaded" );
		var preset = WindowHelper.Preset( WindowPresetKeys.HackFileManager );
		var appWindow = HackApp.Window!.AppWindow;
		string Size() => $"{appWindow.Size.Width}x{appWindow.Size.Height}";
		await WaitUntil(
			() => appWindow.Size.Width >= preset.Width * 0.9 && appWindow.Size.Height >= preset.Height * 0.9,
			$"window resized to the file manager preset {preset.Width}x{preset.Height}", () => $"window is {Size()}" );
		return $"HackFileManager loaded, window {Size()}";
	}

	private static async Task<string> LoadDirectoryTreeStepAsync( CoreSmokeContext ctx )
	{
		HackFileManagerViewModel vm = ctx.Page!.ViewModel;
		FolderTreeViewport tree = ctx.Page.GetOdooDirectoryTree();
		string? wanted = Env( "HACKPDM_SMOKE_DIRECTORY" );
		bool MatchesWanted( FolderRowSnapshot d )
			=> wanted is not { Length: > 0 } || string.Equals( d.Name, wanted, StringComparison.OrdinalIgnoreCase );
		IEnumerable<FolderRowSnapshot> Nodes() => AllTreeNodes( tree );
		static string FormatNodes( IEnumerable<FolderRowSnapshot> list )
			=> string.Join( ", ", list.Select( d => $"{d.FullPath}#{d.DirectoryId}" ) );

		await WaitUntil( () => vm.IsTreeLoaded && Nodes().Any( d => d.DirectoryId is > 0 && MatchesWanted( d ) ),
			"directory tree loaded from server", () => $"[{FormatNodes( Nodes() )}] treeLoaded={vm.IsTreeLoaded}" );

		List<FolderRowSnapshot> all = [ .. Nodes() ];
		FolderRowSnapshot? chosen = wanted is { Length: > 0 }
			? all.Where( MatchesWanted ).Cast<FolderRowSnapshot?>().FirstOrDefault()
			: all.Where( d => d.DirectoryId is > 0 && !d.HasChildren ).Cast<FolderRowSnapshot?>().FirstOrDefault()
				?? all.Where( d => d.DirectoryId is > 0 ).Cast<FolderRowSnapshot?>().FirstOrDefault();
		Require( chosen is not null,
			$"directory '{wanted ?? "<any remote>"}' not in tree: [{FormatNodes( all )}]"
			+ $"; root={OdooDefaults.Instance.HpDirectoryRoot?.name}#{OdooDefaults.Instance.HpDirectoryRoot?.id}" );
		ctx.Directory = chosen;
		return $"{all.Count} nodes; opening {chosen!.Value.FullPath} (id {chosen.Value.DirectoryId})";
	}

	private static async Task<string> OpenDirectoryStepAsync( CoreSmokeContext ctx )
	{
		HackFileManagerView page = ctx.Page!;
		HackFileManagerViewModel vm = page.ViewModel;
		int min = EnvInt( "HACKPDM_SMOKE_MIN_ENTRIES", 1 );

		await SelectTreeDirAsync( page, ctx.Directory!.Value, "tree selection applied" );
		var master = vm.Entries;
		await WaitUntil( () => master.Count >= min && page.TreeSelectionTask is { IsCompleted: true },
			$">= {min} entries listed", () => $"{master.Count} listed" );
		await WaitStable( () => master.Count );
		await WaitUntil( () => vm.IsListLoaded, "IsListLoaded set after the directory loaded" );

		int? gridRows = ( page.GetOdooEntryList().ItemsSource as ICollection )?.Count;
		string statuses = string.Join( " ", master.GroupBy( e => $"{e.Status}/{e.ReprType}" )
			.OrderBy( g => g.Key ).Select( g => $"{g.Key}={g.Count()}" ) );
		string firstFive = string.Join( ", ", master.Take( 5 ).Select( e => e.Name ) );
		return $"{master.Count} entries [{statuses}] grid rows={gridRows}; first: {firstFive}";
	}

	private static async Task<string> SelectEntryHistoryStepAsync( CoreSmokeContext ctx )
	{
		var page = ctx.Page!;
		var vm = page.ViewModel;
		var entry = vm.Entries.FirstOrDefault( e => e.Id is > 0 )
			?? throw new InvalidOperationException( "no entry that exists on the server" );

		page.LowerTabIndex = page.HistoryTabItem;
		page.SelectEntriesForTest( entry );
		await WaitUntil( () => vm.OHistories.Count > 0, $"history rows for {entry.Name}" );
		return $"{entry.Name}: {vm.OHistories.Count} history row(s)";
	}

	private static async Task<string> RevisitContextStepAsync( CoreSmokeContext ctx )
	{
		var before = ctx.Page!;
		var oldVm = before.ViewModel;
		string? folder = oldVm.LastSelectedNodePath;
		var selected = oldVm.SelectedEntries.FirstOrDefault()
			?? throw new InvalidOperationException( "no entry selected before leaving" );
		EntryRow firstRow = oldVm.Entries[ 0 ];
		FileManagerState fmState = ctx.Services.GetRequired<FileManagerState>();
		FolderTreeSnapshot? keptSnapshot = fmState.TreeSnapshot;

		await NavigateToAsync<ProfileManagerView>( NavPageId.ProfileManager, "Profile Manager shown" );
		Require( oldVm.IsDisposed, "the file manager's view model was not disposed when its page was left" );

		Stopwatch sw = Stopwatch.StartNew();
		HackFileManagerView page = ctx.Page = await NavigateToAsync<HackFileManagerView>(
			NavPageId.FileManager, "file manager shown again", p => p != before );
		HackFileManagerViewModel vm = page.ViewModel;
		FolderTreeViewport tree = page.GetOdooDirectoryTree();
		Require( !ReferenceEquals( vm, oldVm ), "the view model was reused instead of made for the new visit" );

		await WaitUntil( () => vm.IsListLoaded && string.Equals( tree.SelectedNodePath, folder, StringComparison.OrdinalIgnoreCase ),
			$"folder {folder} selected again", () => $"selected {tree.SelectedNodePath ?? "nothing"}" );
		await WaitUntil( () => vm.SelectedEntries.Any( r => r.Name == selected.Name ), $"{selected.Name} selected again" );
		await WaitUntil( () => vm.OHistories.Count > 0, "history tab filled again" );

		Require( ReferenceEquals( fmState.TreeSnapshot, keptSnapshot ),
			"the directory tree was fetched again instead of kept" );
		Require( vm.Entries.Any( r => ReferenceEquals( r, firstRow ) ),
			"the folder's rows were fetched again instead of kept" );
		Require( page.LowerTabIndex?.Name == page.HistoryTabItem.Name,
			$"detail tab not restored: {page.LowerTabIndex?.Name}" );
		return $"back in {sw.ElapsedMilliseconds} ms: {folder}, {vm.Entries.Count} kept rows, {selected.Name} selected, history tab";
	}

	private static async Task<string> LiveFileChangesStepAsync( CoreSmokeContext ctx )
	{
		var page = ctx.Page!;
		var vm = page.ViewModel;
		string listed = PwaPaths.ToAbsolute( vm.LastSelectedNodePath )!;
		Directory.CreateDirectory( listed );
		EntryRow edited = vm.Entries.FirstOrDefault( e => e.Id is > 0 )
			?? throw new InvalidOperationException( "no remote row to edit" );
		List<EntryRow> others = [ .. vm.Entries.Where( e => e != edited ) ];

		await File.WriteAllTextAsync( Path.Combine( listed, edited.Name! ), "changed locally" );
		await WaitUntil(
			() => vm.Entries.Any( e => e.Name == edited.Name && !ReferenceEquals( e, edited ) && e.ReprType == EntryReprType.Both ),
			$"{edited.Name} rebuilt as a local + remote row",
			() => string.Join( ", ", vm.Entries.Select( e => $"{e.Name}:{e.ReprType}" ) ) );
		Require( others.All( vm.Entries.Contains ), "other rows were rebuilt too (the whole list reloaded)" );

		string added = Path.Combine( listed, "smoke-live.txt" );
		await File.WriteAllTextAsync( added, "new" );
		await WaitUntil( () => FindEntry( vm, "smoke-live.txt" ) is { ReprType: EntryReprType.Local }, "new local row" );
		File.Delete( added );
		await WaitUntil( () => FindEntry( vm, "smoke-live.txt" ) is null, "deleted file's row removed" );

		int badges = page.BadgesShown;
		await File.WriteAllTextAsync( Path.Combine( PwaPaths.Vault, "smoke-elsewhere.txt" ), "x" );
		await WaitUntil( () => page.BadgesShown > badges, "a change badge on the root folder" );
		return $"{edited.Name} rebuilt, {others.Count} other rows untouched, added + removed a row, badge shown";
	}

	private static async Task<string> EntriesResponsivenessStepAsync( CoreSmokeContext ctx, HackFileManagerView page, FolderRowSnapshot directory )
	{
		HackFileManagerViewModel vm = page.ViewModel;
		(long Max, long LastBusyMs) settle = await WatchStallsAsync( 3000 );
		int realized = CountRealizedEntryRows( page );

		long selectMax = 0;
		for( int i = 0; i < 5 && i < vm.Entries.Count; i++ )
		{
			Stopwatch sw = Stopwatch.StartNew();
			page.SelectEntriesForTest( vm.Entries[ i * 7 % vm.Entries.Count ] );
			selectMax = Math.Max( selectMax, Math.Max( sw.ElapsedMilliseconds, ( await WatchStallsAsync( 300 ) ).Max ) );
		}

		page.SelectEntriesForTest( vm.Entries[ 1 ], vm.Entries[ 2 ], vm.Entries[ 4 ] );
		string shot = await SaveScreenshotAsync( page, "entries" );
		if( Env( "HACKPDM_SMOKE_A11Y" ) == "1" && _extension is not null )
			return shot + await _extension.CaptureAccessibilityShotsAsync( ctx, page );

		string reopen = "no parent folder";
		FolderTreeViewport tree = page.GetOdooDirectoryTree();
		if( tree.TreeProjection is { } proj
			&& proj.GetParent( directory.NodeId ) is { IsValid: true } parentId )
		{
			FolderRowSnapshot parent = CreateRowSnapshot( proj, parentId.Index );
			if( parent.DirectoryId > 0 )
			{
				await SelectTreeDirAsync( page, parent, "parent folder selected" );
				await WatchStallsAsync( 1500 );
				await SelectTreeDirAsync( page, directory, "folder selected again" );
				(long Max, long LastBusyMs) again = await WatchStallsAsync( 3000 );
				reopen = $"max stall {again.Max} ms, busy until +{again.LastBusyMs} ms";
			}
		}

		string mode = vm.IsGroupingEnabled ? "grouped" : "table";
		return $"{vm.Entries.Count} rows ({mode}), {realized} realized; after open: max stall {settle.Max} ms, "
			+ $"busy until +{settle.LastBusyMs} ms; select: max {selectMax} ms; re-open: {reopen}{shot}";
	}

	private static async Task<(long Max, long LastBusyMs)> WatchStallsAsync( int ms )
	{
		var sw = Stopwatch.StartNew();
		long max = 0;
		long lastBusy = 0;
		while( sw.ElapsedMilliseconds < ms )
		{
			Interlocked.Exchange( ref _maxUiStallMs, 0 );
			await Task.Delay( 100 );
			long stall = Interlocked.Read( ref _maxUiStallMs );
			max = Math.Max( max, stall );
			if( stall > 50 )
				lastBusy = sw.ElapsedMilliseconds;
		}
		return ( max, lastBusy );
	}

	private static int CountRealizedEntryRows( DependencyObject root )
	{
		int realized = 0;
		Queue<DependencyObject> queue = new( [ root ] );
		while( queue.Count > 0 )
		{
			DependencyObject d = queue.Dequeue();
			if( d is SelectorItem { DataContext: EntryRow } )
				realized++;
			for( int i = 0, n = VisualTreeHelper.GetChildrenCount( d ); i < n; i++ )
				queue.Enqueue( VisualTreeHelper.GetChild( d, i ) );
		}
		return realized;
	}

	private static async Task<string> PdmWriteOperationsStepAsync( HackFileManagerView page )
	{
		var vm = page.ViewModel;
		string listed = PwaPaths.ToAbsolute( vm.LastSelectedNodePath )
			?? throw new InvalidOperationException( "no active folder path for PDM write ops" );
		Directory.CreateDirectory( listed );

		string smokeName = $"smoke-op-{Guid.NewGuid():N}"[ ..17 ] + $".{ResolveWritableExtension()}";
		string opFile = Path.Combine( listed, smokeName );

		int messageBoxesDismissed = 0;
		MessageBox.TestOpenedCallback = ( box, _ ) =>
		{
			if( box.DefaultButtonForTest is null )
				RecordUnhandled( "MessageBox opened without a default button" );
			messageBoxesDismissed++;
			if( !UiDispatcher.Post( () => box.CloseForTest( DialogResult.OK ) ) )
				box.CloseForTest( DialogResult.OK );
		};

		try
		{
			EntryRow? row = null;
			EntryRow? Lookup() => row = FindEntry( vm, smokeName );
			async Task RunOpAsync(
				Func<object?, Task> execute, Func<bool> done, string what,
				bool verifySelected = false, Func<string>? detail = null )
			{
				page.SelectEntriesForTest( row! );
				if( verifySelected )
					await WaitUntil(
						() => vm.SelectedEntries is [ { } s ] && s.Name == smokeName, $"{smokeName} selected for commit" );
				await execute( null );
				await WaitUntil( done, what, detail );
			}

			await File.WriteAllTextAsync( opFile, "smoke write test v1\n" );
			await WaitUntil( () => Lookup() is { ReprType: EntryReprType.Local }, $"{smokeName} local row detected" );

			await RunOpAsync( vm.CommitSelectedCommand.ExecuteAsync,
				() => Lookup() is { Id: > 0, LatestId: > 0, Status: FileStatus.Ok },
				$"{smokeName} committed to server", verifySelected: true,
				detail: () => row is null ? "missing row" : $"id={row.Id} latest={row.LatestId} status={row.Status}" );
			await RunOpAsync( vm.CheckoutSelectedCommand.ExecuteAsync,
				() => Lookup() is { Checkout: not null }, $"{smokeName} checked out" );
			await RunOpAsync( vm.UndoCheckoutSelectedCommand.ExecuteAsync,
				() => Lookup() is { Checkout: null }, $"{smokeName} undo checkout" );

			File.Delete( opFile );
			await WaitUntil( () => Lookup() is { ReprType: EntryReprType.Remote, Status: FileStatus.Ro },
				$"{smokeName} became remote-only after local delete" );

			await RunOpAsync( vm.GetLatestSelectedCommand.ExecuteAsync,
				() => File.Exists( opFile ) && Lookup() is { ReprType: EntryReprType.Both, Status: FileStatus.Ok },
				$"{smokeName} downloaded via get-latest" );
			await RunOpAsync( vm.LogicalDeleteSelectedCommand.ExecuteAsync,
				() => Lookup() is null, $"{smokeName} logically deleted" );

			Require( messageBoxesDismissed > 0, "Expected completion MessageBox was never displayed" );
			return $"{smokeName}: commit -> checkout -> undo-checkout -> get-latest -> logical-delete ({messageBoxesDismissed} dialog(s))";
		}
		finally
		{
			MessageBox.TestOpenedCallback = null;
			try
			{
				if( File.Exists( opFile ) )
					File.Delete( opFile );
			}
			catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException )
			{
				HackLogger.Warn( nameof( CoreSmokeTestRunner ), $"Could not delete smoke test file '{opFile}': {ex.Message}", ex );
			}
		}
	}

	private static string ResolveWritableExtension()
	{
		var odoo = OdooDefaults.Instance;
		if( odoo.RestrictTypes != true || odoo.ExtToType.ContainsKey( "txt" ) || odoo.ExtToType.ContainsKey( ".txt" ) )
			return "txt";
		return ( odoo.HpTypes ?? [] )
			.Select( t => ( t.file_ext ?? "" ).Trim().TrimStart( '.' ).ToLowerInvariant() )
			.FirstOrDefault( ext => ext.Length > 0 && !SwDocumentTypes.IsSolidWorksExtension( ext ) )
			?? "txt";
	}

	private static async Task<string> CaptureAffectedVisualsAsync( CoreSmokeContext ctx )
	{
		if( _extension is not null && _extension.ShouldSkipVisualCapture( out string reason ) )
			return reason;

		List<string> saved = [];
		HackFileManagerView fmPage = await NavigateToAsync<HackFileManagerView>(
			NavPageId.FileManager, "HackFileManager shown with entries", fm => fm.ViewModel.IsListLoaded );
		await SnapToAsync( saved, WindowRoot, "shell-nav" );
		await SnapToAsync( saved, fmPage, "file-manager", 0 );
		fmPage.ApplyLayoutPresetForTest( WorkspaceLayoutPreset.RightInspector );
		await SnapToAsync( saved, fmPage, "file-manager-docked" );
		fmPage.ApplyLayoutPresetForTest( WorkspaceLayoutPreset.Balanced );
		await Task.Delay( 150 );
		fmPage.ShowTopTab( changes: true );
		await SnapToAsync( saved, fmPage, "file-manager-changes" );
		fmPage.ShowTopTab( changes: false );

		var fmVm = fmPage.ViewModel;
		fmVm.TreeLoadingStatus = "Syncing local workspace folders…";
		fmVm.IsTreeLoading = true;
		fmVm.EntriesLoadingStatus = "Comparing local files (640 / 1,280)…";
		fmVm.IsEntriesProgressIndeterminate = false;
		fmVm.EntriesLoadingPercent = 50;
		fmVm.IsEntriesLoading = true;
		await SnapToAsync( saved, fmPage, "file-manager-loading", 150 );
		fmVm.IsEntriesLoading = false;
		fmVm.IsTreeLoading = false;

		if( _extension is not null )
			await _extension.CaptureExtraVisualsAsync( ctx, saved );

		await CaptureProfileSettingsAndLocateAsync( ctx, saved );
		await CaptureStatusAndSearchPanelsAsync( ctx, saved );

		ctx.Services.GetRequired<LoginSession>().IsLoggedIn = false;
		saved.Add( await NavigateAndSnapAsync<NotLoggedInView>( NavPageId.FileManager, "not-logged-in" ) );
		return $"ui checks + locate + status/search panels passed{string.Concat( saved )}";
	}

	private static async Task CaptureProfileSettingsAndLocateAsync( CoreSmokeContext ctx, List<string> saved )
	{
		ProfileManagerView pmPage = await NavigateToAsync<ProfileManagerView>(
			NavPageId.ProfileManager, "ProfileManager shown" );
		var pmVm = pmPage.ViewModel;
		pmVm.CheckStatusCommand.Execute( null );
		await pmVm.TestConnectionCommand.ExecuteAsync( null );

		string[] requiredCategories = [ ProfileStatusCategory.Login, ProfileStatusCategory.Connection,
			ProfileStatusCategory.Configuration, ProfileStatusCategory.Settings ];
		Require( requiredCategories.All( c => pmVm.OStatus.Any( m => m.Category == c ) ),
			"ProfileManager missing expected Login/Connection/Configuration/Settings status messages" );

		pmVm.SelectedCategoryFilterIndex = 2;
		await WaitUntil(
			() => pmVm.FilteredStatus.All( m => m.Category == ProfileStatusCategory.Connection ) && pmVm.FilteredStatus.Count > 0,
			"ProfileManager Connection filter applied" );
		pmVm.SelectedCategoryFilterIndex = 0;
		await SnapToAsync( saved, pmPage, "profile-manager" );

		pmVm.LoginStatusText = "Loading workspace metadata (nodes, users, types, settings)…";
		pmVm.IsLoggingIn = true;
		await SnapToAsync( saved, pmPage, "profile-manager-loading", 150 );
		pmVm.IsLoggingIn = false;
		pmVm.LoginStatusText = string.Empty;

		saved.Add( await NavigateAndSnapAsync<ConfigurationView>( NavPageId.Configuration, "configuration", 200 ) );

		var settingsPage = await NavigateToAsync<ApplicationSettingsView>(
			NavPageId.Settings, "ApplicationSettingsView shown" );
		settingsPage.SelectSection( ApplicationSettingsView.AboutSectionKey );
		await Task.Delay( 100 );
		settingsPage.SelectSection( ApplicationSettingsView.StatusSectionKey );
		await SnapToAsync( saved, settingsPage, "status-settings", 250 );

		await HackAppHost.LocateInFileManagerAsync( PwaPaths.Segments( @"Projects\Assembly" ), "bolt.sldprt" );
		await WaitUntilLocatedAsync( "bolt.sldprt", "Locate navigated to HackFileManager and selected bolt.sldprt" );
	}

	private static async Task CaptureStatusAndSearchPanelsAsync( CoreSmokeContext ctx, List<string> saved )
	{
		StatusDialogViewModel statusVm = ctx.Services.GetRequired<StatusDialogViewModel>();
		statusVm.AutoClose = false;
		statusVm.ResetProgress( 5 );
		foreach( (StatusMessage status, string msg) in ( (StatusMessage, string)[] )[
			( StatusMessage.PROCESSING, @"Downloading latest version: Projects\Parts\bracket.txt" ),
			( StatusMessage.SUCCESS, @"Committed 2 file(s) to Projects\Assembly" ),
			( StatusMessage.INFO, @"Found 5 entries in Projects\Assembly" ),
			( StatusMessage.WARNING, @"Kept local changes to Projects\Parts\plate.txt" ),
			( StatusMessage.ERROR, @"Checksum mismatch downloading Projects\Parts\nut.sldprt" ),
		] ) {
			statusVm.AddLog( new() { Status = status, Message = msg } );
		}
		statusVm.Advance( 3, 1 );
		statusVm.AddDownloadedBytes( 1_572_864 );
		statusVm.AddUploadedBytes( 524_288 );

		DockablePanelService panels = (DockablePanelService)ctx.Services.GetRequired<IDockablePanelService>();
		panels.SetMinimalMode( DockPanelId.Status, false );
		panels.SetMinimalMode( DockPanelId.Search, false );
		panels.Show( DockPanelId.Status );
		await UiDispatcher.YieldSliceAsync();
		panels.Show( DockPanelId.Search );
		await WaitUntil(
			() => panels.CurrentStatusPage is { IsLoaded: true } && panels.CurrentSearchPage is { IsLoaded: true }
				&& Home is { IsStatusDrawerOpen: true, IsSearchDrawerOpen: true },
			"Docked StatusDialogView and SearchOdooView shown in HomeView" );
		StatusDialogView statusPage = panels.CurrentStatusPage!;
		SearchOdooView searchPage = panels.CurrentSearchPage!;
		async Task SearchForAsync( string term )
		{
			searchPage.ViewModel.FileName = term;
			await searchPage.ViewModel.SearchCommand.ExecuteAsync( null );
		}

		await SearchForAsync( "arm.sldasm" );
		SearchRow armMatch = searchPage.ViewModel.SearchResultsList
			.OrderByDescending( r => r.Directory?.Contains( "Assembly", StringComparison.OrdinalIgnoreCase ) == true )
			.FirstOrDefault( r => string.Equals( r.Name, "arm.sldasm", StringComparison.OrdinalIgnoreCase ) )
			?? throw new InvalidOperationException( "Search did not return arm.sldasm" );
		searchPage.ViewModel.LocateCommand.Execute( armMatch );
		await WaitUntilLocatedAsync( "arm.sldasm", "Search locate selected arm.sldasm in HackFileManager" );

		await SearchForAsync( string.Empty );
		await SnapToAsync( saved, WindowRoot, "shell-docked-extensions", 250 );

		panels.SetMinimalMode( DockPanelId.Search, true );
		panels.SetMinimalMode( DockPanelId.Status, true );
		await WaitUntil(
			() => statusPage.IsMinimalMode && searchPage.IsMinimalMode && statusVm.OStatus.Count >= 1
				&& statusVm.InfoCount >= 1 && statusVm.WarningCount >= 1 && statusVm.ErrorCount >= 1,
			"Minimal Search and Status categories shown" );
		await Task.Delay( 200 );
		statusPage.OpenHoverPopupForTest( StatusMessage.ERROR );
		await SnapToAsync( saved, WindowRoot, "shell-minimal-extensions", 150 );

		statusPage.ClickHoverPopupForTest();
		panels.ShowFull( DockPanelId.Search );
		await WaitUntil( () => !statusPage.IsMinimalMode && !searchPage.IsMinimalMode,
			"Full Status and Search restored from minimal mode" );

		await panels.DetachAsync( DockPanelId.Status );
		await WaitUntil( () => statusPage.ParentWindow is not null && statusPage.IsLoaded, "StatusDialogView detached" );
		await SnapToAsync( saved, statusPage, "status-dialog" );
		panels.SetMinimalMode( DockPanelId.Status, true );
		await WaitUntil( () => statusPage.IsMinimalMode, "Detached StatusDialogView switched to minimal mode" );
		statusPage.OpenHoverPopupForTest( StatusMessage.WARNING );
		await Task.Delay( 100 );
		panels.Dock( DockPanelId.Status );
		await WaitUntil( () => Home is { IsStatusDrawerOpen: true } && statusPage.ParentWindow is null && statusPage.IsLoaded,
			"StatusDialogView re-docked" );
		panels.SetMinimalMode( DockPanelId.Status, false );
		panels.Close( DockPanelId.Status );
		await WaitUntil( () => Home is { IsStatusDrawerOpen: false }, "StatusDialogView closed" );

		await panels.DetachAsync( DockPanelId.Search );
		await WaitUntil( () => panels.CurrentSearchPage is { IsLoaded: true }, "SearchOdooView detached" );
		await SnapToAsync( saved, searchPage, "search" );
		panels.Dock( DockPanelId.Search );
		await WaitUntil( () => Home is { IsSearchDrawerOpen: true } && searchPage.IsLoaded, "SearchOdooView re-docked" );
		panels.Close( DockPanelId.Search );
		await WaitUntil( () => Home is { IsSearchDrawerOpen: false }, "SearchOdooView closed" );
	}

	internal static Task WaitUntilLocatedAsync( string fileName, string what )
		=> WaitUntil(
			() => ActiveFrame.Content is HackFileManagerView { IsLoaded: true } fm && fm.ViewModel.IsListLoaded
				&& fm.ViewModel.SelectedEntries.Any( e => string.Equals( e.Name, fileName, StringComparison.OrdinalIgnoreCase ) ),
			what );

	private static EntryRow? FindEntry( HackFileManagerViewModel vm, string name )
		=> vm.Entries.FirstOrDefault( e => e.Name == name );

	private static Task SelectTreeDirAsync( HackFileManagerView page, FolderRowSnapshot dir, string what )
	{
		FolderTreeViewport tree = page.GetOdooDirectoryTree();
		_ = tree.TrySelectByNameOrPath( dir.FullPath, out string? _ );
		return WaitUntil(
			() => tree.SelectedNodeId == dir.NodeId && string.Equals( tree.SelectedNodePath, dir.FullPath, StringComparison.OrdinalIgnoreCase ),
			what );
	}

	internal static async Task<TPage> NavigateToAsync<TPage>(
		NavPageId menu, string what, Func<TPage, bool>? ready = null ) where TPage : FrameworkElement
	{
		HackAppHost.Services.GetRequired<INavigationService>().NavigateTo( menu );
		Frame frame = ActiveFrame;
		await WaitUntil( () => frame.Content is TPage { IsLoaded: true } p && ( ready is null || ready( p ) ),
			what, () => $"frame shows {frame.Content?.GetType().Name ?? "nothing"}" );
		return (TPage)frame.Content;
	}

	internal static async Task<string> NavigateAndSnapAsync<TPage>(
		NavPageId menu, string tag, int delayMs = 0,
		Action<TPage>? prepare = null, Func<TPage, bool>? ready = null, bool wholeWindow = false ) where TPage : FrameworkElement
	{
		TPage target = await NavigateToAsync<TPage>( menu, $"{typeof( TPage ).Name} shown", ready );
		prepare?.Invoke( target );
		return await SaveScreenshotAsync( wholeWindow ? WindowRoot : target, tag, delayMs );
	}

	internal static async Task SnapToAsync( List<string> saved, UIElement el, string tag, int delayMs = 200 )
		=> saved.Add( await SaveScreenshotAsync( el, tag, delayMs ) );

	internal static async Task<string> SaveScreenshotAsync( UIElement element, string? suffix = null, int delayMs = 0 )
	{
		if( delayMs > 0 )
			await Task.Delay( delayMs );
		string? path = Env( "HACKPDM_SMOKE_SCREENSHOT" );
		if( path is not { Length: > 0 } )
			return "";
		if( suffix is not null )
			path = Path.Combine( Path.GetDirectoryName( path ) ?? "",
				$"{Path.GetFileNameWithoutExtension( path )}-{suffix}{Path.GetExtension( path )}" );
		try
		{
			await Task.Delay( 300 );
			await UiDispatcher.YieldSliceAsync();
			RenderTargetBitmap bitmap = new();
			await bitmap.RenderAsync( element );
			await UiDispatcher.YieldSliceAsync();
			var pixels = await bitmap.GetPixelsAsync();
			await UiDispatcher.YieldSliceAsync();
			byte[] bgra = pixels.ToArray();
			int width = bitmap.PixelWidth, height = bitmap.PixelHeight;
			await Task.Run( async () =>
			{
				Directory.CreateDirectory( Path.GetDirectoryName( Path.GetFullPath( path ) )! );
				await File.WriteAllBytesAsync( path, PngEncoder.FromBgra( bgra, width, height ) );
			} );
			return $"; screenshot {width}x{height} at {path}";
		}
		catch( Exception e )
		{
			return $"; no screenshot: {e.GetType().Name}: {e.Message}";
		}
	}

	internal static IEnumerable<FolderRowSnapshot> AllTreeNodes( FolderTreeViewport tree )
	{
		if( tree.TreeProjection is not { } proj )
			yield break;

		FolderTreeSnapshot snapshot = proj.Snapshot;
		for( int i = 0; i < snapshot.Count; i++ )
		{
			if( !snapshot.IsTombstoned( i ) )
				yield return CreateRowSnapshot( proj, i );
		}
	}

	private static FolderRowSnapshot CreateRowSnapshot( FolderTreeProjection proj, int index )
	{
		FolderTreeSnapshot snapshot = proj.Snapshot;
		ref readonly TreeNodeRecord rec = ref snapshot.GetRecord( index );
		FolderNodeId nodeId = new( index );
		return new FolderRowSnapshot(
			nodeId,
			proj.FindVisibleRow( nodeId ),
			snapshot.GetName( index ),
			snapshot.MaterializeFullPath( index ),
			rec.DirectoryId,
			FolderTreeProjection.ResolveOrigin( in rec ),
			rec.Depth,
			rec.IsDeleted,
			rec.ExistsLocally,
			rec.ChildCount > 0,
			proj.IsNodeExpanded( nodeId ),
			proj.IsLastSibling( nodeId ),
			proj.SelectedNode == nodeId,
			IsDirectMatch: false );
	}

	internal static async Task WaitUntil( Func<bool> condition, string what, Func<string>? detail = null )
	{
		var sw = Stopwatch.StartNew();
		while( !condition() )
		{
			if( sw.Elapsed > StepTimeout )
				throw new TimeoutException( $"timed out waiting for {what}{( detail is null ? "" : $" ({detail()})" )}" );
			await Task.Delay( 100 );
		}
	}

	internal static async Task WaitStable( Func<int> value, int quietMs = 750 )
	{
		int last = value();
		Stopwatch quiet = Stopwatch.StartNew();
		Stopwatch total = Stopwatch.StartNew();
		while( quiet.ElapsedMilliseconds < quietMs && total.Elapsed < StepTimeout )
		{
			await Task.Delay( 100 );
			int now = value();
			if( now != last )
			{
				last = now;
				quiet.Restart();
			}
		}
	}

	private static async Task<bool> Step( string name, Func<Task<string>> body )
	{
		var sw = Stopwatch.StartNew();
		Interlocked.Exchange( ref _maxUiStallMs, 0 );
		bool ok;
		string detail, logDetail;
		try
		{
			detail = logDetail = await body();
			ok = true;
		}
		catch( Exception ex )
		{
			detail = ex.Message;
			logDetail = ex.ToString();
			ok = false;
		}

		long stall = Interlocked.Read( ref _maxUiStallMs );
		lock( _reportLock )
			_steps.Add( new( name, ok, sw.ElapsedMilliseconds, stall, detail ) );
		Log( $"{( ok ? "PASS" : "FAIL" )} {name} ({sw.ElapsedMilliseconds} ms, max UI stall {stall} ms): {logDetail}" );
		return ok && !HasUnhandled();
	}

	private static void StartUiStallProbe()
		=> _ = Task.Run( async () =>
		{
			while( Volatile.Read( ref _finished ) == 0 )
			{
				var sw = Stopwatch.StartNew();
				TaskCompletionSource ran = new( TaskCreationOptions.RunContinuationsAsynchronously );
				if( !UiDispatcher.Post( () => ran.TrySetResult() ) )
					return;
				await ran.Task;
				long waited = sw.ElapsedMilliseconds, current;
				while( waited > ( current = Interlocked.Read( ref _maxUiStallMs ) )
					&& Interlocked.CompareExchange( ref _maxUiStallMs, waited, current ) != current ) { }
				await Task.Delay( 16 );
			}
		} );

	private static void Log( string message )
	{
		Console.WriteLine( $"[smoke {_total.Elapsed:mm\\:ss\\.fff}] {message}" );
		Console.Out.Flush();
	}

	private static void Finish( int exitCode )
	{
		if( Interlocked.Exchange( ref _finished, 1 ) == 1 )
			return;
		string path = Env( "HACKPDM_SMOKE_REPORT", Path.Combine( Environment.CurrentDirectory, "smoke-report.json" ) );
		try
		{
			SmokeReport report;
			lock( _reportLock )
				report = new( exitCode == 0, exitCode, _total.ElapsedMilliseconds, [ .. _steps ], [ .. _unhandled ] );
			if( Path.GetDirectoryName( Path.GetFullPath( path ) ) is { Length: > 0 } parent )
				Directory.CreateDirectory( parent );
			using FileStream fs = File.Create( path );
			JsonSerializer.Serialize( fs, report, SmokeJsonContext.Default.SmokeReport );
			Log( $"report written to {path}" );
		}
		catch( Exception ex )
		{
			Log( $"could not write report: {ex.Message}" );
		}
		Log( exitCode == 0 ? "SMOKE TEST PASSED" : $"SMOKE TEST FAILED (exit {exitCode})" );
		Environment.Exit( exitCode );
	}
}