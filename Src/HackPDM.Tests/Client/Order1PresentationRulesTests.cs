namespace HackPDM.Tests.Client;

public sealed class Order1PresentationRulesTests
{
	[Fact]
	public void ActionRules_P0_1_CanRestoreSelected_GatesOnDeletedRemoteEntries()
	{
		EntryRow deletedRemote = new() { Id = 10, Name = "old.sldprt", Status = FileStatus.Dt };
		EntryRow activeRemote = new() { Id = 11, Name = "ok.sldprt", Status = FileStatus.Ok };
		EntryRow deletedNoId = new() { Id = null, Name = "ghost.sldprt", Status = FileStatus.Dt };

		Assert.True( ActionRules.CanRestoreSelected( [ deletedRemote ] ) );
		Assert.True( ActionRules.CanRestoreSelected( [ activeRemote, deletedRemote ] ) );
		Assert.False( ActionRules.CanRestoreSelected( [ deletedRemote ], isOperationBusy: true ) );
		Assert.False( ActionRules.CanRestoreSelected( [ activeRemote ] ) );
		Assert.False( ActionRules.CanRestoreSelected( [ deletedNoId ] ) );
		Assert.False( ActionRules.CanRestoreSelected( [] ) );

		PromptSpec prompt = ActionRules.BuildRestoreSelectedPrompt( 2 );
		Assert.Contains( "2", prompt.Message );
		Assert.Equal( "Restore Entries", prompt.Caption );
	}

	[Fact]
	public void ActionRules_Tradeoff7_WorkstationLockBlocksCommitAndNormalUndoAndEnablesForceUndo()
	{
		EntryRow sameMachine = new()
		{
			Id = 20,
			Name = "local.sldprt",
			Status = FileStatus.Cm,
			Checkout = new HpUser { id = 5, name = "Alice" },
			CheckoutNodeId = 100,
			CheckoutNodeName = "MY-PC",
			IsCheckedOutByMeOnOtherNode = false,
		};
		EntryRow otherMachineFlagged = new()
		{
			Id = 21,
			Name = "remote-lock.sldprt",
			Status = FileStatus.Co,
			Checkout = new HpUser { id = 5, name = "Alice" },
			CheckoutNodeId = 200,
			CheckoutNodeName = "OTHER-PC",
			IsCheckedOutByMeOnOtherNode = true,
		};
		EntryRow otherMachineByNodeId = new()
		{
			Id = 22,
			Name = "node-mismatch.sldprt",
			Status = FileStatus.Cm,
			Checkout = new HpUser { id = 5, name = "Alice" },
			CheckoutNodeId = 200,
			CheckoutNodeName = "LAB-PC",
			IsCheckedOutByMeOnOtherNode = false,
		};
		EntryRow checkedOutByOtherUser = new()
		{
			Id = 23,
			Name = "bob.sldprt",
			Status = FileStatus.Co,
			Checkout = new HpUser { id = 9, name = "Bob" },
			CheckoutNodeId = 200,
			CheckoutNodeName = "BOB-PC",
			IsCheckedOutByMeOnOtherNode = false,
		};

		// Same machine: normal commit + normal undo allowed, force-undo disabled
		Assert.True( ActionRules.CanCommitSelected( [ sameMachine ], isOperationBusy: false, currentUserId: 5, currentNodeId: 100 ) );
		Assert.True( ActionRules.CanUndoCheckoutSelected( [ sameMachine ], currentUserId: 5, isOperationBusy: false, currentNodeId: 100 ) );
		Assert.False( ActionRules.CanForceUndoOtherMachine( [ sameMachine ], currentUserId: 5, currentNodeId: 100 ) );

		// Other machine (flagged on EntryRow): normal commit + normal undo blocked, force-undo enabled
		Assert.False( ActionRules.CanCommitSelected( [ otherMachineFlagged ] ) );
		Assert.False( ActionRules.CanUndoCheckoutSelected( [ otherMachineFlagged ], currentUserId: 5 ) );
		Assert.True( ActionRules.CanForceUndoOtherMachine( [ otherMachineFlagged ] ) );
		Assert.False( ActionRules.CanForceUndoOtherMachine( [ otherMachineFlagged ], isOperationBusy: true ) );

		// Other machine detected via user+node mismatch even when status is Cm
		Assert.False( ActionRules.CanCommitSelected( [ otherMachineByNodeId ], isOperationBusy: false, currentUserId: 5, currentNodeId: 100 ) );
		Assert.False( ActionRules.CanUndoCheckoutSelected( [ otherMachineByNodeId ], currentUserId: 5, isOperationBusy: false, currentNodeId: 100 ) );
		Assert.True( ActionRules.CanForceUndoOtherMachine( [ otherMachineByNodeId ], currentUserId: 5, currentNodeId: 100 ) );

		// Checked out by a different user: force-undo other machine must stay disabled
		Assert.False( ActionRules.CanForceUndoOtherMachine( [ checkedOutByOtherUser ], currentUserId: 5, currentNodeId: 100 ) );

		PromptSpec forcePrompt = ActionRules.BuildForceUndoOtherMachinePrompt( [ otherMachineFlagged, otherMachineByNodeId ] );
		Assert.Contains( "OTHER-PC", forcePrompt.Message );
		Assert.Contains( "LAB-PC", forcePrompt.Message );
		Assert.Contains( "Force Undo Checkout", forcePrompt.Caption );
	}

	[Fact]
	public void ActionRules_Tradeoff8_CanForceGetLatestAndOverwritePrompts()
	{
		EntryRow localMod = new() { Id = 30, Name = "mod.sldprt", Status = FileStatus.Lm, ReprType = EntryReprType.Both };
		EntryRow checkedOut = new() { Id = 31, Name = "cm.sldprt", Status = FileStatus.Cm, ReprType = EntryReprType.Both };
		EntryRow syncedOk = new() { Id = 32, Name = "ok.sldprt", Status = FileStatus.Ok, ReprType = EntryReprType.Both };
		EntryRow remoteOnly = new() { Id = 33, Name = "ro.sldprt", Status = FileStatus.Ro, ReprType = EntryReprType.Remote };
		EntryRow localOnly = new() { Id = null, Name = "lo.sldprt", Status = FileStatus.Lo, ReprType = EntryReprType.Local };
		EntryRow deleted = new() { Id = 34, Name = "dt.sldprt", Status = FileStatus.Dt, ReprType = EntryReprType.Both };

		Assert.True( ActionRules.CanForceGetLatest( [ localMod ] ) );
		Assert.True( ActionRules.CanForceGetLatest( [ checkedOut ] ) );
		Assert.True( ActionRules.CanForceGetLatest( [ syncedOk ] ) );
		Assert.False( ActionRules.CanForceGetLatest( [ localMod ], isOperationBusy: true ) );
		Assert.False( ActionRules.CanForceGetLatest( [ remoteOnly ] ) );
		Assert.False( ActionRules.CanForceGetLatest( [ localOnly ] ) );
		Assert.False( ActionRules.CanForceGetLatest( [ deleted ] ) );

		PromptSpec forcePrompt = ActionRules.BuildForceGetLatestPrompt( 2 );
		Assert.Contains( "2", forcePrompt.Message );
		Assert.Null( ActionRules.BuildGetLatestOverwritePrompt( [] ) );
		PromptSpec? overwritePrompt = ActionRules.BuildGetLatestOverwritePrompt( [ "/vault/mod.sldprt" ] );
		Assert.NotNull( overwritePrompt );
		Assert.Contains( "mod.sldprt", overwritePrompt!.Message );
	}

	[Fact]
	public void ActionRules_Tradeoff26AndP2_5_GatesPermanentDeleteOnAdminAndPreviewOnNonDeleted()
	{
		EntryRow remoteOk = new() { Id = 40, LatestId = 400, Name = "part.sldprt", Status = FileStatus.Ok };
		EntryRow remoteDeleted = new() { Id = 41, LatestId = 401, Name = "gone.sldprt", Status = FileStatus.Dt };

		// Upfront admin gate (#26) while keeping 2-arg overload compatible
		Assert.True( ActionRules.CanPermanentDeleteSelected( [ remoteOk ], isOperationBusy: false, isPdmAdmin: true ) );
		Assert.False( ActionRules.CanPermanentDeleteSelected( [ remoteOk ], isOperationBusy: false, isPdmAdmin: false ) );
		Assert.False( ActionRules.CanPermanentDeleteSelected( [ remoteOk ], isOperationBusy: true, isPdmAdmin: true ) );
		Assert.True( ActionRules.CanPermanentDeleteSelected( [ remoteOk ] ) );

		// Preview upload blocked on deleted entries
		Assert.True( ActionRules.CanUploadPreview( [ remoteOk ] ) );
		Assert.False( ActionRules.CanUploadPreview( [ remoteDeleted ] ) );
	}

	[Fact]
	public void EntryListRules_Tradeoff26_ExcludesDeletedEntriesFromRemotePending()
	{
		List<EntryRow> rows =
		[
			new() { Id = 1, Name = "ro.sldprt", Status = FileStatus.Ro },
			new() { Id = 2, Name = "nv.sldprt", Status = FileStatus.Nv },
			new() { Id = 3, Name = "co.sldprt", Status = FileStatus.Co },
			new() { Id = 4, Name = "dt.sldprt", Status = FileStatus.Dt },
			new() { Id = 5, Name = "lm.sldprt", Status = FileStatus.Lm },
		];

		(List<EntryRow> localPending, List<EntryRow> remotePending, int modifiedCount) = EntryListRules.CollectChangeBuckets( rows );
		Assert.Single( localPending );
		Assert.Equal( 1, modifiedCount );
		Assert.Equal( [ "ro.sldprt", "nv.sldprt", "co.sldprt" ], remotePending.Select( static r => r.Name ) );
		Assert.DoesNotContain( remotePending, static r => r.Status == FileStatus.Dt );
	}

	[Fact]
	public async Task CheckoutDecisionFlow_RePlansOnDeclinedDependenciesAndForwardsForceOtherMachine()
	{
		StubWorkflow workflow = new();
		StubDialogs dialogs = new();
		CheckoutDecisionFlow flow = new( workflow, dialogs );

		// 1. Checkout with dependencies ACCEPTED -> keeps initial plan digest
		dialogs.Enqueue( DialogResult.Yes );
		CheckoutExecutionChoice? accepted = await flow.ResolveCheckoutAsync( [ 10 ] );
		Assert.NotNull( accepted );
		Assert.True( accepted!.IncludeDependencies );
		Assert.Equal( "checkout-digest-deps:True", accepted.ExpectedPlanDigest );
		Assert.Single( workflow.CheckoutPlanRequests );

		// 2. Checkout with dependencies DECLINED (W2.9) -> re-plans with IncludeDependencies = false
		workflow.CheckoutPlanRequests.Clear();
		dialogs.Enqueue( DialogResult.No );
		CheckoutExecutionChoice? declined = await flow.ResolveCheckoutAsync( [ 10 ] );
		Assert.NotNull( declined );
		Assert.False( declined!.IncludeDependencies );
		Assert.Equal( "checkout-digest-deps:False", declined.ExpectedPlanDigest );
		Assert.Equal( 2, workflow.CheckoutPlanRequests.Count );
		Assert.True( workflow.CheckoutPlanRequests[ 0 ].IncludeDependencies );
		Assert.False( workflow.CheckoutPlanRequests[ 1 ].IncludeDependencies );

		// 3. UnCheckout with forceOtherMachine = true (#7) + declined deps + revert Yes
		workflow.UnCheckoutPlanRequests.Clear();
		dialogs.Enqueue( DialogResult.No );  // decline dependencies -> triggers narrowed re-plan
		dialogs.Enqueue( DialogResult.Yes ); // revert local changes
		CheckoutExecutionChoice? forced = await flow.ResolveUnCheckoutAsync( [ 20 ], forceOtherMachine: true );
		Assert.NotNull( forced );
		Assert.False( forced!.IncludeDependencies );
		Assert.True( forced.RevertLocalChanges );
		Assert.True( forced.ForceOtherMachine );
		Assert.Equal( "uncheckout-digest-deps:False-force:True", forced.ExpectedPlanDigest );
		Assert.Equal( 2, workflow.UnCheckoutPlanRequests.Count );
		Assert.All( workflow.UnCheckoutPlanRequests, static r => Assert.True( r.ForceOtherMachine ) );
		Assert.True( workflow.UnCheckoutPlanRequests[ 0 ].IncludeDependencies );
		Assert.False( workflow.UnCheckoutPlanRequests[ 1 ].IncludeDependencies );
	}

	[Fact]
	public async Task DialogServiceContract_Tradeoff10_ConfirmWithOptionDefaultFallbackRespectsConfirmation()
	{
		StubDialogs dialogs = new();
		IDialogService service = dialogs;

		Assert.Equal( "Also delete unmodified local files", ActionRules.DeleteUnmodifiedLocalFilesOptionLabel );

		dialogs.Enqueue( DialogResult.Yes );
		ConfirmWithOptionResult confirmedUnchecked = await service.ConfirmWithOptionAsync(
			"Delete?", "Logical Delete", ActionRules.DeleteUnmodifiedLocalFilesOptionLabel, defaultOptionChecked: false );
		Assert.True( confirmedUnchecked.Confirmed );
		Assert.False( confirmedUnchecked.OptionChecked );

		dialogs.Enqueue( DialogResult.Cancel );
		ConfirmWithOptionResult cancelledEvenIfDefaultTrue = await service.ConfirmWithOptionAsync(
			"Delete?", "Logical Delete", ActionRules.DeleteUnmodifiedLocalFilesOptionLabel, defaultOptionChecked: true );
		Assert.False( cancelledEvenIfDefaultTrue.Confirmed );
		Assert.False( cancelledEvenIfDefaultTrue.OptionChecked );
	}

	[Fact]
	public void ColumnRules_P1_10_ResolveGroupedColumnsOrdersHeadersAndWidthsFromSavedSettings()
	{
		Dictionary<string, OdooEntryColumnID?> saved = new( StringComparer.Ordinal )
		{
			[ nameof( EntryRow.Status ) ] = new()
			{
				BindingPath = nameof( EntryRow.Status ),
				Column = new() { Header = "State", DisplayIndex = 0, Width = 88, AutoSize = false },
			},
			[ nameof( EntryRow.Name ) ] = new()
			{
				BindingPath = nameof( EntryRow.Name ),
				Column = new() { Header = "File", DisplayIndex = 1, Width = 240, AutoSize = true },
			},
			[ nameof( EntryRow.Size ) ] = new()
			{
				BindingPath = nameof( EntryRow.Size ),
				Column = new() { Header = "Bytes", DisplayIndex = 2, Width = 60, AutoSize = false },
			},
			[ nameof( EntryRow.Type ) ] = new()
			{
				BindingPath = nameof( EntryRow.Type ),
				Column = new() { Header = "Kind", DisplayIndex = 3, Width = 80, AutoSize = false },
			},
		};

		IReadOnlyList<GroupedColumnLayoutItem> layout = ColumnRules.ResolveGroupedColumns( saved );
		Assert.Equal( ColumnRules.DefaultGroupedColumnOrder.Count, layout.Count );
		Assert.Equal( nameof( EntryRow.Status ), layout[ 0 ].Property );
		Assert.Equal( "State", layout[ 0 ].Header );
		Assert.Equal( 1, layout[ 0 ].GridColumnIndex );
		Assert.Equal( 88, layout[ 0 ].Width );
		Assert.False( layout[ 0 ].AutoSize );

		Assert.Equal( nameof( EntryRow.Name ), layout[ 1 ].Property );
		Assert.Equal( "File", layout[ 1 ].Header );
		Assert.Equal( 2, layout[ 1 ].GridColumnIndex );
		Assert.True( layout[ 1 ].AutoSize );
		Assert.True( layout[ 1 ].MinWidth >= 180 );

		// Size saved as 60 is clamped up to MinVisibleWidth(Size) == 90
		Assert.Equal( nameof( EntryRow.Size ), layout[ 2 ].Property );
		Assert.Equal( "Bytes", layout[ 2 ].Header );
		Assert.Equal( 3, layout[ 2 ].GridColumnIndex );
		Assert.Equal( 90, layout[ 2 ].Width );

		Assert.Equal( nameof( EntryRow.Type ), layout[ 3 ].Property );
		Assert.Equal( "Kind", layout[ 3 ].Header );
		Assert.Equal( 4, layout[ 3 ].GridColumnIndex );

		Assert.Equal( "State", ColumnRules.ResolveColumnHeader( nameof( EntryRow.Status ), saved ) );
		Assert.Equal( "Local Date", ColumnRules.ResolveColumnHeader( nameof( EntryRow.LocalDate ), saved ) );

		// Fallback with null saved settings preserves default order with Name auto-sized
		IReadOnlyList<GroupedColumnLayoutItem> defaultLayout = ColumnRules.ResolveGroupedColumns( savedColumns: null );
		Assert.Equal( ColumnRules.DefaultGroupedColumnOrder, defaultLayout.Select( static c => c.Property ) );
		Assert.True( defaultLayout[ 0 ].AutoSize );
	}

	private sealed class StubDialogs : IDialogService
	{
		private readonly Queue<DialogResult> _answers = new();

		public void Enqueue( DialogResult result ) => _answers.Enqueue( result );

		public Task<DialogResult> ShowMessageAsync(
			string message,
			string? caption = null,
			MessageBoxButtons buttons = MessageBoxButtons.OK,
			MessageBoxIcon icon = MessageBoxIcon.Information )
			=> Task.FromResult( _answers.Count > 0 ? _answers.Dequeue() : DialogResult.Cancel );

		public async Task<bool> ConfirmAsync( string message, string caption, MessageBoxIcon icon = MessageBoxIcon.Question )
			=> DialogRules.IsConfirmResultApproved(
				await ShowMessageAsync( message, caption, MessageBoxButtons.YesNoCancel, icon ) );
	}

	private sealed class StubWorkflow : IPdmWorkflowService
	{
		public List<PlanCheckoutRequest> CheckoutPlanRequests { get; } = [];
		public List<PlanUnCheckoutRequest> UnCheckoutPlanRequests { get; } = [];

		public IPdmOperationLock OperationLock { get; } = new PdmOperationLock();
		public bool HasActiveCommit => false;

		public Task<PdmResult<CheckoutPlanDto>> PlanCheckoutAsync( PlanCheckoutRequest request, CancellationToken ct = default )
		{
			CheckoutPlanRequests.Add( request );
			int[] requested = [ .. request.EntryIds ?? [] ];
			int[] deps = request.IncludeDependencies ? [ 99 ] : [];
			CheckoutPlanDto dto = new(
				PlanDigest: $"checkout-digest-deps:{request.IncludeDependencies}",
				RequestedEntryIds: requested,
				TargetEntryIds: [ .. requested, .. deps ],
				DependencyEntryIds: deps,
				AlreadyCheckedOutToOtherIds: [],
				LocalModifiedPaths: [] );
			return Task.FromResult( PdmResult<CheckoutPlanDto>.Success( dto ) );
		}

		public Task<PdmResult<UnCheckoutPlanDto>> PlanUnCheckoutAsync( PlanUnCheckoutRequest request, CancellationToken ct = default )
		{
			UnCheckoutPlanRequests.Add( request );
			int[] deps = request.IncludeDependencies ? [ 88 ] : [];
			UnCheckoutPlanDto dto = new(
				PlanDigest: $"uncheckout-digest-deps:{request.IncludeDependencies}-force:{request.ForceOtherMachine}",
				TargetEntryIds: [ .. request.EntryIds, .. deps ],
				DependencyEntryIds: deps,
				ModifiedLocalPaths: [ "/vault/edited.sldprt" ] );
			return Task.FromResult( PdmResult<UnCheckoutPlanDto>.Success( dto ) );
		}

		public Task<PdmResult<SessionStatusDto>> SignInAsync( SignInCommand command, IProgress<PdmProgressEvent>? progress = null, CancellationToken ct = default ) => throw new NotImplementedException();
		public Task<PdmResult> SignOutAsync( CancellationToken ct = default ) => throw new NotImplementedException();
		public Task<PdmResult<GetLatestPlanDto>> PlanGetLatestAsync( PlanGetLatestRequest request, CancellationToken ct = default ) => throw new NotImplementedException();
		public Task<PdmResult<DownloadOutcomeDto>> ExecuteGetLatestAsync( ExecuteGetLatestCommand command, IProgress<PdmProgressEvent>? progress = null, OperationPauseController? pause = null, CancellationToken ct = default ) => throw new NotImplementedException();
		public Task<PdmResult<CheckoutOutcomeDto>> ExecuteCheckoutAsync( ExecuteCheckoutCommand command, IProgress<PdmProgressEvent>? progress = null, OperationPauseController? pause = null, CancellationToken ct = default ) => throw new NotImplementedException();
		public Task<PdmResult<UnCheckoutOutcomeDto>> ExecuteUnCheckoutAsync( ExecuteUnCheckoutCommand command, IProgress<PdmProgressEvent>? progress = null, CancellationToken ct = default ) => throw new NotImplementedException();
		public Task<PdmResult<CommitPlanDto>> PlanCommitAsync( PlanCommitRequest request, IProgress<PdmProgressEvent>? progress = null, CancellationToken ct = default ) => throw new NotImplementedException();
		public Task<PdmResult<CommitOutcomeDto>> ExecuteCommitAsync( ExecuteCommitCommand command, IProgress<PdmProgressEvent>? progress = null, OperationPauseController? pause = null, CancellationToken ct = default ) => throw new NotImplementedException();
		public Task<PdmResult<DeletePlanDto>> PlanLogicalDeleteAsync( PlanLogicalDeleteRequest request, CancellationToken ct = default ) => throw new NotImplementedException();
		public Task<PdmResult<DeleteOutcomeDto>> ExecuteLogicalDeleteAsync( ExecuteLogicalDeleteCommand command, IProgress<PdmProgressEvent>? progress = null, CancellationToken ct = default ) => throw new NotImplementedException();
		public Task<PdmResult<RestorePlanDto>> PlanRestoreDeletedAsync( PlanRestoreRequest request, CancellationToken ct = default ) => throw new NotImplementedException();
		public Task<PdmResult<RestoreOutcomeDto>> ExecuteRestoreDeletedAsync( ExecuteRestoreCommand command, IProgress<PdmProgressEvent>? progress = null, CancellationToken ct = default ) => throw new NotImplementedException();
		public Task<PdmResult<PermanentDeletePlanDto>> PlanPermanentDeleteAsync( PlanPermanentDeleteRequest request, CancellationToken ct = default ) => throw new NotImplementedException();
		public Task<PdmResult<DeleteOutcomeDto>> ExecutePermanentDeleteAsync( ExecutePermanentDeleteCommand command, IProgress<PdmProgressEvent>? progress = null, CancellationToken ct = default ) => throw new NotImplementedException();
		public Task<PdmResult<VersionDownloadPlanDto>> PlanVersionDownloadAsync( PlanVersionDownloadRequest request, CancellationToken ct = default ) => throw new NotImplementedException();
		public Task<PdmResult<DownloadOutcomeDto>> ExecuteDownloadVersionsAsync( ExecuteDownloadVersionsCommand command, IProgress<PdmProgressEvent>? progress = null, OperationPauseController? pause = null, CancellationToken ct = default ) => throw new NotImplementedException();
		public Task<PdmResult<PreviewUploadOutcomeDto>> UploadPreviewImageAsync( UploadPreviewImageCommand command, CancellationToken ct = default ) => throw new NotImplementedException();
		public Task<PdmResult<LocalDeletePlanDto>> PlanLocalDeleteAsync( PlanLocalDeleteRequest request, CancellationToken ct = default ) => throw new NotImplementedException();
		public Task<PdmResult<LocalDeleteOutcomeDto>> ExecuteLocalDeleteAsync( ExecuteLocalDeleteCommand command, CancellationToken ct = default ) => throw new NotImplementedException();
		public Task<PdmResult<DownloadOutcomeDto>> ExecuteResumeDownloadAsync( IProgress<PdmProgressEvent>? progress = null, OperationPauseController? pause = null, CancellationToken ct = default ) => throw new NotImplementedException();
		public Task<PdmResult> ClearResumableDownloadAsync( CancellationToken ct = default ) => throw new NotImplementedException();
		public bool PrepareForShutdown() => true;
		public Task WaitActiveCommitCleanupAsync( TimeSpan timeout ) => Task.CompletedTask;
	}
}