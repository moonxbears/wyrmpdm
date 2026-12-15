
namespace HackPDM.Tests.Client;

[Collection( SharedStateCollection.Name )]
public sealed class M4_2FileManagerPolicyTests
{
	[Fact]
	public void WorkspaceLayoutPolicy_ClampsAndAppliesDropZones()
	{
		WorkspaceLayoutSettings layout = new();
		Assert.Equal( LayoutRules.MinFoldersWidth, LayoutRules.ApplyFoldersSplitterDelta( layout, 200, -500 ) );
		Assert.Equal( LayoutRules.MaxFoldersWidth, LayoutRules.ApplyFoldersSplitterDelta( layout, 200, 900 ) );

		layout.DetailsDock = DetailsDockPosition.Bottom;
		Assert.Equal( LayoutRules.MaxDetailsHeight, LayoutRules.ApplyInspectorSplitterDelta( layout, 240, -500 ) );

		layout.DetailsDock = DetailsDockPosition.Right;
		Assert.Equal( LayoutRules.MinDetailsRightWidth, LayoutRules.ApplyInspectorSplitterDelta( layout, 300, 500 ) );

		Assert.True( LayoutRules.ApplyPaneDrop( layout, "Folders", nameof( FolderDockSide.Right ) ) );
		Assert.Equal( FolderDockSide.Right, layout.FoldersDock );
		Assert.True( LayoutRules.ApplyPaneDrop( layout, "Details", nameof( DetailsDockPosition.Bottom ) ) );
		Assert.Equal( DetailsDockPosition.Bottom, layout.DetailsDock );

		var beforePlacement = layout.PreviewPlacement;
		Assert.True( LayoutRules.ApplyPaneDrop( layout, "Preview", "SwapPreview" ) );
		Assert.NotEqual( beforePlacement, layout.PreviewPlacement );
		Assert.False( LayoutRules.ApplyPaneDrop( layout, "Unknown", "Left" ) );
	}

	[Fact]
	public void EntryColumnLayoutPolicy_ResolvesDateWidthAndSavesStarAndFixedColumns()
	{
		var dateSpec = ColumnRules.ResolveColumn( nameof( EntryRow.RemoteDate ), savedEntry: null, defaultEntry: null );
		Assert.False( dateSpec.AutoSize );
		Assert.Equal( 180, dateSpec.Width );
		Assert.Equal( 180, ColumnRules.ResolveColumn( nameof( EntryRow.LocalDate ),
			new() { BindingPath = nameof( EntryRow.LocalDate ), Column = new() { Header = "Local Date", Width = 150 } }, null ).Width );

		OdooEntryColumnID starSaved = new()
		{
			BindingPath = nameof( EntryRow.Name ),
			Column = new() { Header = "File Name", AutoSize = true, Width = 0, DisplayIndex = 0 },
		};
		var starSpec = ColumnRules.ResolveColumn( nameof( EntryRow.Name ), starSaved, defaultEntry: null );
		Assert.True( starSpec.AutoSize );
		Assert.Equal( 180, starSpec.MinWidth );

		Dictionary<string, OdooEntryColumnID?> map = new();
		ColumnRules.SaveColumnState(
			map, nameof( EntryRow.Size ), "Size", fallbackIndex: 2, order: 1,
			isStar: false, isAbsolute: true, widthValue: 112.4, actualWidth: 112.4, minWidth: null,
			toNormalWidth: w => w * 0.5 );
		Assert.True( map.TryGetValue( nameof( EntryRow.Size ), out var saved ) );
		Assert.NotNull( saved );
		Assert.Equal( 1, saved!.Column.DisplayIndex );
		Assert.False( saved.Column.AutoSize );
		Assert.Equal( 56, saved.Column.Width );
	}

	[Fact]
	public void SelectionRangePlanner_ComputesContiguousRangesAndReconciles()
	{
		Assert.Equal(
			[ new IndexRange( 1, 3 ), new IndexRange( 7, 1 ), new IndexRange( 10, 2 ) ],
			SelectionRules.ComputeContiguousRanges( [ 1, 2, 3, 7, 10, 11 ] ) );

		EntryRow oldA = new() { Name = "a.sldprt" };
		EntryRow newA = new() { Name = "a.sldprt", Size = 42 };
		EntryRow keptB = new() { Name = "b.slddrw" };
		EntryRow removedC = new() { Name = "c.sldasm" };
		HashSet<EntryRow> current = [ newA, keptB ];
		Dictionary<EntryRow, EntryRow?> replacements = new() { [ oldA ] = newA, [ removedC ] = null };
		Assert.Equal( [ newA, keptB ], SelectionRules.ReconcileSelection( [ oldA, keptB, removedC ], current, replacements ) );

		var toExpand = SelectionRules.FindGroupIndicesToExpand(
			[ (true, [ newA ]), (false, [ keptB ]), (false, [ removedC ]) ], new HashSet<EntryRow> { keptB } );
		Assert.Equal( [ 1 ], toExpand );
	}

	[Fact]
	public void FolderBadgePolicy_RateLimitsBurstAndResolvesVisibleCollapsedAncestor()
	{
		long windowStart = 0;
		int count = 0;
		Assert.True( FolderBadgeRules.ShouldShowBadge( 1000, null, LocalChangeKind.Created, ref windowStart, ref count ) );
		Assert.False( FolderBadgeRules.ShouldShowBadge(
			1020, (1000, LocalChangeKind.Created), LocalChangeKind.Updated, ref windowStart, ref count ) );
		Assert.False( FolderBadgeRules.ShouldShowBadge(
			1100, (1000, LocalChangeKind.Created), LocalChangeKind.Created, ref windowStart, ref count ) );
		Assert.True( FolderBadgeRules.ShouldShowBadge(
			1060, (1000, LocalChangeKind.Created), LocalChangeKind.Updated, ref windowStart, ref count ) );

		DirectoryNode collapsedMid = TestKit.Dir( "Mid", 2, children: TestKit.Dir( "Sub", 3 ) );
		DirectoryNode root = TestKit.Dir( "Root", 1, children: collapsedMid );
		HashSet<DirectoryNode> expanded = [ root ];
		Assert.Same( collapsedMid, FolderBadgeRules.ResolveVisibleNode(
			root, [ "Mid", "Sub" ], expanded.Contains, n => n.Children, n => n.Name ) );

		FolderTreeSnapshot badgeSnapshot = FolderTreeSnapshot.FromDirectoryNode( root );
		FolderTreeProjection badgeProjection = new( badgeSnapshot, FolderExpansionIntent.CreateDefault( baseExpandDepth: 1 ) );
		FolderBadgeStore badgeStore = new();
		Assert.True( badgeStore.RecordChange( @"Root\Mid\Sub", LocalChangeKind.Created, badgeProjection, nowTickMs: 1_000 ) );
		Assert.True( badgeStore.TryGetEntry( @"Root\Mid", out FolderBadgeEntry entry ) );
		Assert.Equal( "( + ) created", entry.DisplayText );
		Assert.Equal( 1, badgeStore.Count );
	}

	[Fact]
	public void FolderTreeSnapshotProjection_ComputesOriginsLastSiblingFilterAndNearestAncestor()
	{
		DirectoryNode root = TestKit.Dir( "Root", 1, existsLocally: true,
			TestKit.Dir( "Alpha", 2, existsLocally: true, TestKit.Dir( "Bracket", 4, existsLocally: true ) ),
			TestKit.Dir( "Beta", 3, existsLocally: false ) );

		FolderTreeSnapshot snapshot = FolderTreeSnapshot.FromDirectoryNode( root );
		FolderExpansionIntent intent = new(
			baseExpandDepth: 1,
			new HashSet<string>( StringComparer.OrdinalIgnoreCase ) { "Root", @"Root\Alpha" },
			new HashSet<string>( StringComparer.OrdinalIgnoreCase ) );
		FolderTreeProjection projection = new( snapshot, intent );

		Assert.Equal( 4, projection.VisibleCount );
		FolderRowSnapshot rootRow = projection.GetSlot( 0 );
		FolderRowSnapshot alphaRow = projection.GetSlot( 1 );
		FolderRowSnapshot bracketRow = projection.GetSlot( 2 );
		FolderRowSnapshot betaRow = projection.GetSlot( 3 );

		Assert.Equal( FolderOriginKind.Synced, rootRow.Origin );
		Assert.False( alphaRow.IsLastSibling );
		Assert.Equal( FolderOriginKind.Synced, alphaRow.Origin );
		Assert.True( bracketRow.IsLastSibling );
		Assert.True( projection.TryResolveAncestorAtDepth( bracketRow.NodeId, 1, out FolderNodeId alphaAncestor ) );
		Assert.Equal( alphaRow.NodeId, alphaAncestor );
		Assert.False( projection.IsLastSibling( alphaAncestor ) );
		Assert.True( betaRow.IsLastSibling );
		Assert.Equal( FolderOriginKind.RemoteOnly, betaRow.Origin );

		Assert.True( projection.TryApplyFilter( "Brack", folderFilters: null, CancellationToken.None ) );
		Assert.Equal( 4, projection.TotalCount );
		Assert.Equal( 3, projection.ShownCount );
		Assert.Equal( 3, projection.VisibleCount );

		int nearestIdx = snapshot.FindNearestAncestor( @"Root\Alpha\MissingChild" );
		Assert.True( nearestIdx >= 0 );
		Assert.Equal( @"Root\Alpha", snapshot.MaterializeFullPath( nearestIdx ) );

		using CancellationTokenSource canceled = new();
		canceled.Cancel();
		Assert.False( projection.TryApplyFilter( "Brack", folderFilters: null, canceled.Token ) );
		Assert.False( projection.TryUpdateSnapshot( snapshot, canceled.Token ) );
	}

	[Fact]
	public void WatcherBatchPolicy_RespectsPlatformPathComparerAndReconcilesDeletes()
	{
		Dictionary<string, LocalFileChange> queue = new( PwaPaths.PathComparer );
		string filePath = Path.Combine( PwaPaths.Vault, "Asm", "part.sldprt" );
		WatcherRules.MergeQueuedChange( queue, new LocalFileChange( filePath, LocalChangeKind.Created, false ) );
		WatcherRules.MergeQueuedChange( queue, new LocalFileChange( filePath, LocalChangeKind.Deleted, false ) );
		Assert.Empty( queue );

		Dictionary<string, int> index = WatcherRules.BuildNameIndex( [ new EntryRow { Name = "Part.sldprt" } ] );
		Assert.Equal( OperatingSystem.IsWindows(), index.ContainsKey( "part.sldprt" ) );
		Assert.True( index.ContainsKey( "Part.sldprt" ) );

		using PwaScope pwa = new( create: false );
		DirectoryNode root = TestKit.Dir( "root", 1, existsLocally: true, TestKit.Dir( "Sub", 0, existsLocally: true ) );
		FolderTreeSnapshot snapshot = FolderTreeSnapshot.FromDirectoryNode( root );
		ClassifiedWatcherBatch batch = WatcherRules.ClassifyChanges(
			[ new LocalFileChange( Path.Combine( pwa.Absolute, "Sub" ), LocalChangeKind.Deleted, IsDirectory: false ) ],
			listed: @"root\Sub", activeFolder: @"root\Sub", treeSnapshot: snapshot,
			entriesLoading: false, out FolderTreeSnapshot? updatedSnapshot, directoryExists: _ => false );
		Assert.True( batch.TreeChanged );
		Assert.True( batch.ReloadCurrentEntries );
		Assert.Equal( "root", batch.FallbackSelectedPath );
		Assert.NotNull( updatedSnapshot );
		Assert.False( updatedSnapshot!.TryFindBySegments( [ "Sub" ], out _ ) );
	}

	[Fact]
	public void EntryListPresentationLogic_PartitionsBucketsSortsAndMatchesSelection()
	{
		List<EntryRow> rows =
		[
			new() { Name = "b.sldprt", Status = FileStatus.Lm, Size = 200 },
			new() { Name = "a.sldprt", Status = FileStatus.Lo, Size = 50 },
			new() { Name = "c.sldprt", Status = FileStatus.Nv, Size = 100 },
			new() { Name = "d.sldprt", Status = FileStatus.Ok, Size = 300 },
			new() { Name = "e.sldprt", Status = FileStatus.Dt, Size = 150 },
		];
		EntryListResult result = new( rows, RemoteCount: 4, LocalOnlyCount: 1, LocalAndRemoteCount: 2 );
		PreparedEntriesPresentation prepared = EntryListRules.PreparePresentation( result, ( nameof( EntryRow.Name ), Descending: false ) );
		Assert.Equal( [ "a.sldprt", "b.sldprt", "c.sldprt", "d.sldprt", "e.sldprt" ], prepared.Rows.Select( r => r.Name ) );
		Assert.Equal( 2, prepared.LocalPending.Count );
		EntryRow remotePending = Assert.Single( prepared.RemotePending );
		Assert.Equal( "c.sldprt", remotePending.Name );
		Assert.Equal( 1, prepared.ModifiedCount );

		EntryLabelsSnapshot labels = EntryListRules.FormatLabels( result, prepared.LocalPending.Count, prepared.RemotePending.Count, prepared.ModifiedCount );
		Assert.Equal( "Entries: 5", labels.EntriesLabel );
		Assert.Equal( "Local Only: 1", labels.EntriesLabelLocal );
		Assert.Equal( "Remote Only: 2", labels.EntriesLabelRemote );
		Assert.Equal( "Modified / Checked Out: 1", labels.EntriesLabelModified );
		Assert.Equal( "Changes (3)", labels.ChangesTabHeader );

		var restored = EntryListRules.MatchSelectionToRestore( [ "b.sldprt" ], @"Root\Asm", @"root\asm", prepared.Rows );
		Assert.Equal( "b.sldprt", Assert.Single( restored ).Name );
	}

	[Fact]
	public void FileManagerActionPolicy_EnforcesS3FixesAndCommandEnablement()
	{
		Assert.False( ActionRules.GetLatestDirectoryWithDeleted() );
		Assert.Equal( FileManagerRefresh.All, ActionRules.RefreshScopeForSelectionAction() );
		Assert.Null( ActionRules.BuildOperationOutcomeMessage( wasCancelled: true, hasErrors: false ) );
		Assert.Equal( "Completed!", ActionRules.BuildOperationOutcomeMessage( wasCancelled: false, hasErrors: false ) );

		CheckoutPlanDto emptyCheckoutPlan = new( "d1", [ 1 ], [ 1 ], [], [], [] );
		UnCheckoutPlanDto emptyUncheckoutPlan = new( "d2", [ 1 ], [], [] );
		Assert.Null( ActionRules.BuildDependencyPrompt( emptyCheckoutPlan ) );
		Assert.Null( ActionRules.BuildDependencyPrompt( emptyUncheckoutPlan ) );
		Assert.Null( ActionRules.BuildUncheckoutRevertPrompt( emptyUncheckoutPlan ) );

		CheckoutPlanDto checkoutPlanWithDeps = new( "d3", [ 1 ], [ 1, 2, 3 ], [ 2, 3 ], [], [] );
		UnCheckoutPlanDto uncheckoutPlanWithEdits = new( "d4", [ 1 ], [ 2, 3 ], [ "/vault/a.sldprt" ] );
		Assert.Contains( "2 additional dependency", ActionRules.BuildDependencyPrompt( checkoutPlanWithDeps )!.Message );
		Assert.Contains( "a.sldprt", ActionRules.BuildUncheckoutRevertPrompt( uncheckoutPlanWithEdits )!.Message );
		Assert.Equal( [ "/v/b.sldprt" ], ActionRules.FindRemainingFiles(
			[ "/v/a.sldprt", "/v/b.sldprt" ], p => p.EndsWith( "b.sldprt", StringComparison.Ordinal ) ) );

		EntryRow checkedOutByOther = new() { Id = 10, Status = FileStatus.Ok, Checkout = new HpUser { id = 99 } };
		EntryRow checkedOutByMe = new() { Id = 11, Status = FileStatus.Cm, Checkout = new HpUser { id = 5 } };
		EntryRow remoteCheckedOut = new() { Id = 12, Status = FileStatus.Co, Checkout = new HpUser { id = 5 } };
		Assert.False( ActionRules.CanUndoCheckoutSelected( [ checkedOutByOther ], currentUserId: 5 ) );
		Assert.False( ActionRules.CanUndoCheckoutSelected( [ remoteCheckedOut ], currentUserId: 5 ) );
		Assert.True( ActionRules.CanUndoCheckoutSelected( [ checkedOutByMe ], currentUserId: 5 ) );
		Assert.False( ActionRules.CanCommitSelected( [ checkedOutByMe ], isOperationBusy: true ) );
	}

	[Fact]
	public void FileManagerActionPolicy_LocksAllMutatingAndOpenActions_WhileAllowingGraphInspection()
	{
		DirectoryRef syncedDir = new( "Asm", 10, @"root\Asm", IsRemoteOnly: false );
		EntryRow availableRemote = new()
			{ Id = 1, LatestId = 100, Name = "a.sldprt", ReprType = EntryReprType.Both, Status = FileStatus.Ok };
		EntryRow checkedOutByMe = new()
		{
			Id = 2,
			LatestId = 101,
			Name = "b.sldprt",
			ReprType = EntryReprType.Both,
			Status = FileStatus.Cm,
			Checkout = new HpUser { id = 5 },
		};
		EntryRow[] selection = [ availableRemote, checkedOutByMe ];

		foreach( Func<bool, bool> check in ( Func<bool, bool>[] )[
			b => ActionRules.CanRunRemoteDirectoryOp( syncedDir, b ),
			b => ActionRules.CanCommitDirectory( syncedDir, b ),
			b => ActionRules.CanOpenDirectory( syncedDir, b ),
			b => ActionRules.CanLocalDeleteDirectory( syncedDir, b ),
			b => ActionRules.CanGetLatestSelected( selection, b ),
			b => ActionRules.CanCheckoutSelected( selection, b ),
			b => ActionRules.CanUndoCheckoutSelected( selection, currentUserId: 5, b ),
			b => ActionRules.CanCommitSelected( selection, b ),
			b => ActionRules.CanLogicalDeleteSelected( selection, b ),
			b => ActionRules.CanPermanentDeleteSelected( selection, b ),
			b => ActionRules.CanLocalDeleteSelected( selection, b ),
			b => ActionRules.CanOpenSelected( selection, b ),
			b => ActionRules.CanOpenSelectedLatestLocal( selection, b ),
			b => ActionRules.CanOpenSelectedLatestRemote( selection, b ),
			b => ActionRules.CanOpenSelectedFolders( selection, b ),
			b => ActionRules.CanUploadPreview( [ availableRemote ], selectedHistoryVersionId: 100, b ),
			b => ActionRules.CanRunHistoryAction( b ),
			b => ActionRules.CanResumeSavedDownload( hasResumableDownload: true, b ),
			b => ActionRules.CanClearSavedDownload( hasResumableDownload: true, b ),
		] ) {
			Assert.True( check( false ) );
			Assert.False( check( true ) );
		}
	}

	[Fact]
	public void WorkspaceLayoutPolicy_SanitizesNonFiniteInputsAndSplitterDeltas()
	{
		foreach( var (clamp, min, max) in ( (Func<double, double>, double, double)[] )[
			( LayoutRules.ClampFoldersWidth, LayoutRules.MinFoldersWidth, LayoutRules.MaxFoldersWidth ),
			( LayoutRules.ClampDetailsHeight, LayoutRules.MinDetailsHeight, LayoutRules.MaxDetailsHeight ),
			( LayoutRules.ClampDetailsRightWidth, LayoutRules.MinDetailsRightWidth, LayoutRules.MaxDetailsRightWidth ),
			( LayoutRules.ClampPreviewBottomWidth, LayoutRules.MinPreviewBottomWidth, LayoutRules.MaxPreviewBottomWidth ),
			( LayoutRules.ClampPreviewRightHeight, LayoutRules.MinPreviewRightHeight, LayoutRules.MaxPreviewRightHeight ),
		] )
			foreach( double bad in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity } )
				Assert.InRange( clamp( bad ), min, max );

		WorkspaceLayoutSettings layout = new();
		double nextFolders = LayoutRules.ApplyFoldersSplitterDelta( layout, 250, double.NaN );
		Assert.True( double.IsFinite( nextFolders ) );
		Assert.Equal( 250, nextFolders );
		Assert.Equal( 250, layout.FoldersPaneWidth );

		layout.FoldersPaneWidth = double.NaN;
		Assert.True( double.IsFinite( LayoutRules.ApplyFoldersSplitterDelta( layout, double.NaN, double.PositiveInfinity ) ) );
		Assert.Equal( LayoutRules.MinFoldersWidth, layout.FoldersPaneWidth );

		layout.DetailsDock = DetailsDockPosition.Bottom;
		Assert.Equal( 240, LayoutRules.ApplyInspectorSplitterDelta( layout, 240, double.NaN ) );
		Assert.Equal( 240, layout.DetailsPaneHeight );

		layout.DetailsDock = DetailsDockPosition.Right;
		double nextDetailsWidth = LayoutRules.ApplyInspectorSplitterDelta( layout, double.NaN, double.NegativeInfinity );
		Assert.True( double.IsFinite( nextDetailsWidth ) );
		Assert.Equal( layout.DetailsRightWidth, nextDetailsWidth );

		layout.DetailsDock = DetailsDockPosition.Bottom;
		Assert.Equal( 260, LayoutRules.ApplyDetailsPreviewSplitterDelta( layout, 260, double.NaN ) );
		Assert.Equal( 260, layout.PreviewPaneSize );

		layout.DetailsDock = DetailsDockPosition.Right;
		layout.PreviewPaneSize = double.NaN;
		Assert.True( double.IsFinite( LayoutRules.ApplyDetailsPreviewSplitterDelta( layout, double.NaN, double.NaN ) ) );
		Assert.Equal( LayoutRules.MinPreviewRightHeight, layout.PreviewPaneSize );
	}

	[Fact]
	public void EntryRowDisplayName_OmitsMatchingTypeExtensionAndSortsByDisplayName()
	{
		Assert.Equal( "Bracket", new EntryRow { Name = "Bracket.SLDPRT", Type = "sldprt" }.DisplayName );
		Assert.Equal( "archive.tar", new EntryRow { Name = "archive.tar.gz", Type = "gz" }.DisplayName );
		Assert.Equal( "part", new EntryRow { Name = "part.sldprt", Type = ".sldprt" }.DisplayName );
		Assert.Equal( "README", new EntryRow { Name = "README", Type = "" }.DisplayName );
		Assert.Equal( "notes.txt", new EntryRow { Name = "notes.txt", Type = null }.DisplayName );
		Assert.Equal( "notes.txt", new EntryRow { Name = "notes.txt", Type = "pdf" }.DisplayName );
		Assert.Equal( ".gitignore", new EntryRow { Name = ".gitignore", Type = "gitignore" }.DisplayName );
		Assert.Equal( "foo_txt", new EntryRow { Name = "foo_txt", Type = "txt" }.DisplayName );
		Assert.Equal( "", new EntryRow { Name = null, Type = "txt" }.DisplayName );

		Assert.DoesNotContain( nameof( EntryRow.FullName ), EntryRowKeys.Names );
		Assert.False( EntryRowKeys.TryGetSortKey( nameof( EntryRow.FullName ), out _ ) );
		Assert.False( EntryRowKeys.TryGetGroupKey( nameof( EntryRow.FullName ), out _ ) );

		List<EntryRow> rows =
		[
			new() { Name = "bracket-1.sldprt", Type = "sldprt" },
			new() { Name = "bracket.sldprt", Type = "sldprt" },
		];
		EntryListResult result = new( rows, RemoteCount: 2, LocalOnlyCount: 0, LocalAndRemoteCount: 2 );
		var prepared = EntryListRules.PreparePresentation( result, ( nameof( EntryRow.Name ), Descending: false ) );
		Assert.Equal( [ "bracket.sldprt", "bracket-1.sldprt" ], prepared.Rows.Select( r => r.Name ) );
	}

	[Fact]
	public void EntryColumns_OmitFullNameByDefaultAndMigrateLegacySavedSettings()
	{
		OdooEntryColumns defaults = new();
		Assert.False( defaults.Columns.ContainsKey( nameof( EntryRow.FullName ) ) );
		Assert.True( defaults.Columns[ nameof( EntryRow.Name ) ]!.Column.AutoSize );

		Dictionary<string, OdooEntryColumnID?> legacy = new()
		{
			[ nameof( EntryRow.Name ) ] = new() { BindingPath = nameof( EntryRow.Name ), Column = new() { DisplayIndex = 0, Header = "Name", Width = 200, AutoSize = false } },
			[ nameof( EntryRow.FullName ) ] = new() { BindingPath = nameof( EntryRow.FullName ), Column = new() { DisplayIndex = 1, Header = "Full Name", Width = 240, AutoSize = true } },
			[ nameof( EntryRow.Type ) ] = new() { BindingPath = nameof( EntryRow.Type ), Column = new() { DisplayIndex = 2, Header = "Type", Width = 70, AutoSize = false } },
			[ nameof( EntryRow.RemoteDate ) ] = new() { BindingPath = nameof( EntryRow.RemoteDate ), Column = new() { DisplayIndex = 7, Header = "Remote Date", Width = 150, AutoSize = false } },
		};

		Assert.True( ColumnRules.MigrateLegacyColumns( legacy ) );
		Assert.False( legacy.ContainsKey( nameof( EntryRow.FullName ) ) );
		Assert.True( legacy[ nameof( EntryRow.Name ) ]!.Column.AutoSize );
		Assert.Equal( 0, legacy[ nameof( EntryRow.Name ) ]!.Column.DisplayIndex );
		Assert.Equal( 1, legacy[ nameof( EntryRow.Type ) ]!.Column.DisplayIndex );
		Assert.Equal( 2, legacy[ nameof( EntryRow.RemoteDate ) ]!.Column.DisplayIndex );
		Assert.False( ColumnRules.MigrateLegacyColumns( legacy ) );
	}

	[Fact]
	public void PathCopyRules_ResolvesRelativeAndAbsolutePathsForFoldersAndEntries()
	{
		using PwaScope pwa = new( create: false );
		string normalizedVault = Path.TrimEndingDirectorySeparator( Path.GetFullPath( pwa.Absolute ) );

		// Breadcrumb folder paths (root, nested, and custom root name)
		Assert.Equal( "root", PathCopyRules.ResolveFolderRelativePath( "root", [ "root" ] ) );
		Assert.Equal( normalizedVault, PathCopyRules.ResolveFolderAbsolutePath( "root", [ "root" ], vaultRoot: normalizedVault ) );
		Assert.Equal( @"root\Projects\Parts", PathCopyRules.ResolveFolderRelativePath( @"root\Projects\Parts", [ "root", "Projects", "Parts" ] ) );
		Assert.Equal(
			Path.Combine( normalizedVault, "Projects", "Parts" ),
			PathCopyRules.ResolveFolderAbsolutePath( @"root\Projects\Parts", [ "root", "Projects", "Parts" ], vaultRoot: normalizedVault ) );
		Assert.Equal(
			@"VaultRoot\Projects\Parts",
			PathCopyRules.ResolveFolderRelativePath( @"VaultRoot\Projects\Parts", [ "VaultRoot", "Projects", "Parts" ] ) );
		Assert.Equal(
			Path.Combine( normalizedVault, "Projects", "Parts" ),
			PathCopyRules.ResolveFolderAbsolutePath( @"VaultRoot\Projects\Parts", [ "VaultRoot", "Projects", "Parts" ], vaultRoot: normalizedVault ) );

		// Remote, synced (Both), local-only, and fallback entry paths
		EntryRow remote = new()
		{
			Id = 10,
			Name = "Bracket.SLDPRT",
			Type = "sldprt",
			FullName = "root / Projects / Parts / Bracket.SLDPRT",
			ReprType = EntryReprType.Remote,
		};
		EntryRow synced = new()
		{
			Id = 11,
			Name = "Assy.SLDASM",
			Type = "sldasm",
			FullName = @"root\Projects\Parts\Assy.SLDASM",
			ReprType = EntryReprType.Both,
		};
		string localFullPath = Path.Combine( normalizedVault, "Projects", "Parts", "Draft.txt" );
		EntryRow localOnly = new()
		{
			Id = null,
			Name = "Draft.txt",
			Type = "txt",
			FullName = localFullPath,
			ReprType = EntryReprType.Local,
		};
		EntryRow fallback = new()
		{
			Name = "Loose.pdf",
			Type = "pdf",
			FullName = null,
		};

		Assert.Equal( @"root\Projects\Parts\Bracket.SLDPRT", PathCopyRules.ResolveEntryRelativePath( remote, @"root\Projects\Parts", vaultRoot: normalizedVault ) );
		Assert.Equal( Path.Combine( normalizedVault, "Projects", "Parts", "Bracket.SLDPRT" ), PathCopyRules.ResolveEntryAbsolutePath( remote, @"root\Projects\Parts", vaultRoot: normalizedVault ) );

		Assert.Equal( @"root\Projects\Parts\Assy.SLDASM", PathCopyRules.ResolveEntryRelativePath( synced, @"root\Projects\Parts", vaultRoot: normalizedVault ) );
		Assert.Equal( Path.Combine( normalizedVault, "Projects", "Parts", "Assy.SLDASM" ), PathCopyRules.ResolveEntryAbsolutePath( synced, @"root\Projects\Parts", vaultRoot: normalizedVault ) );

		Assert.Equal( @"root\Projects\Parts\Draft.txt", PathCopyRules.ResolveEntryRelativePath( localOnly, @"root\Projects\Parts", vaultRoot: normalizedVault ) );
		Assert.Equal( localFullPath, PathCopyRules.ResolveEntryAbsolutePath( localOnly, @"root\Projects\Parts", vaultRoot: normalizedVault ) );

		Assert.Equal( @"root\Projects\Parts\Loose.pdf", PathCopyRules.ResolveEntryRelativePath( fallback, @"root\Projects\Parts", vaultRoot: normalizedVault ) );
		Assert.Equal( Path.Combine( normalizedVault, "Projects", "Parts", "Loose.pdf" ), PathCopyRules.ResolveEntryAbsolutePath( fallback, @"root\Projects\Parts", vaultRoot: normalizedVault ) );

		// Multi-selection formatting
		string? multiRelative = PathCopyRules.FormatEntryPaths( [ remote, localOnly ], absolute: false, @"root\Projects\Parts", vaultRoot: normalizedVault );
		Assert.Equal(
			$"root\\Projects\\Parts\\Bracket.SLDPRT{Environment.NewLine}root\\Projects\\Parts\\Draft.txt",
			multiRelative );
		string? multiAbsolute = PathCopyRules.FormatEntryPaths( [ remote, localOnly ], absolute: true, @"root\Projects\Parts", vaultRoot: normalizedVault );
		Assert.Equal(
			$"{Path.Combine( normalizedVault, "Projects", "Parts", "Bracket.SLDPRT" )}{Environment.NewLine}{localFullPath}",
			multiAbsolute );

		// ActionRules enablement
		Assert.False( ActionRules.CanCopySelectedRelativePath( [] ) );
		Assert.False( ActionRules.CanCopySelectedAbsolutePath( [] ) );
		Assert.True( ActionRules.CanCopySelectedRelativePath( [ remote ], @"root\Projects\Parts", vaultRoot: normalizedVault ) );
		Assert.True( ActionRules.CanCopySelectedAbsolutePath( [ remote ], @"root\Projects\Parts", vaultRoot: normalizedVault ) );
	}
}