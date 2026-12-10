namespace HackPDM.Tests.Operations;

/// <summary>
/// Regression tests covering Order 1 parity across downloads, checkouts, logical/directory restore,
/// dependency-aware SolidWorks temp staging, unified temp paths, safe moves, and plan-digest enforcement.
/// </summary>
[Collection( SharedStateCollection.Name )]
public sealed class Order1ParityRegressionTests
{
	[Fact]
	public async Task ExecuteRestoreDeletedAsync_WithMultipleDirectoryIds_CallsDirectoryRestoreAndPopulatesOutcome()
	{
		await using OdooTestHost host = OdooMock.Create()
			.On( HpDirectory.ModelName, "restore", new { restored_dir_ids = new[] { 20, 21 } } )
			.On( HpDirectory.ModelName, "get_all_entry_ids", call => call.IntArg( 5 ) == 20
				? new[] { 201 } : new[] { 202 } )
			.OnRows( HpEntry.ModelName, "search_read",
				new { id = 201, name = "a.txt", deleted = true },
				new { id = 202, name = "b.txt", deleted = true } )
			.On( HpEntry.ModelName, "write", true )
			.Host();

		PdmWorkflowService wf = host.Workflow();
		PdmResult<RestorePlanDto> plan = await wf.PlanRestoreDeletedAsync(
			new PlanRestoreRequest( DirectoryIds: [ 20, 21 ], Recursive: true ) );
		Assert.True( plan.IsSuccess, plan.Error?.Message );

		PdmResult<RestoreOutcomeDto> outcome = await wf.ExecuteRestoreDeletedAsync(
			new ExecuteRestoreCommand(
				DirectoryIds: [ 20, 21 ],
				Recursive: true,
				ExpectedPlanDigest: plan.Value!.PlanDigest ) );
		Assert.True( outcome.IsSuccess, outcome.Error?.Message );
		Assert.Equal( 2, outcome.Value!.RestoredDirectoryCount );
		Assert.Equal( [ 20, 21 ], outcome.Value.RestoredDirectoryIds );
		Assert.Equal( 2, outcome.Value.RestoredEntryIds.Count );
		Assert.Equal( 0, outcome.Value.FailedCount );
		Assert.Contains( host.Calls, c => c.Is( HpDirectory.ModelName, "restore" ) );
	}

	[Fact]
	public async Task EntryFileService_DownloadVersionToTemp_StagesSolidWorksDependenciesUnderSharedVersionRoot()
	{
		byte[] asmBytes = "asm-binary"u8.ToArray();
		byte[] partBytes = "part-binary"u8.ToArray();
		await using OdooTestHost host = OdooMock.Create()
			.On( HpVersion.ModelName, "get_recursive_dependency_versions", new[] { 901, 902 } )
			.On( HpVersion.ModelName, "read", call =>
			{
				bool wantsContents = call.FieldsJson.Contains( nameof( HpVersion.file_contents ), StringComparison.Ordinal );
				int[] ids = call.IntArrayArg( 5 );
				return ids.Select( vid => vid == 901
					? OdooRows.Version( 901, "robot.SLDASM", asmBytes, wcn: @"root\Assemblies\robot.SLDASM", includeContents: wantsContents )
					: OdooRows.Version( 902, "gear.SLDPRT", partBytes, wcn: @"root\Parts\Gearbox\gear.SLDPRT", includeContents: wantsContents ) ).ToArray();
			} )
			.Host();

		HpVersion rootAsm = TestKit.HpVer( 901, "robot.SLDASM", asmBytes, wcn: @"root\Assemblies\robot.SLDASM" );
		EntryFileService files = new();
		string stagedAsmDir = await files.DownloadVersionAsync( rootAsm, toTemp: true );

		string expectedRoot = PdmPathHelpers.VersionTempRoot( 901 );
		string expectedAsmPath = Path.Combine( expectedRoot, "Assemblies", "robot.SLDASM" );
		string expectedPartPath = Path.Combine( expectedRoot, "Parts", "Gearbox", "gear.SLDPRT" );

		Assert.Equal( Path.GetDirectoryName( expectedAsmPath ), stagedAsmDir );
		Assert.True( File.Exists( expectedAsmPath ) );
		Assert.True( File.Exists( expectedPartPath ) );
		Assert.Equal( asmBytes, File.ReadAllBytes( expectedAsmPath ) );
		Assert.Equal( partBytes, File.ReadAllBytes( expectedPartPath ) );
		Assert.Contains( host.Calls, c => c.Is( HpVersion.ModelName, "get_recursive_dependency_versions" ) );
	}

	[Fact]
	public async Task PdmWorkflowService_EnforcesExpectedPlanDigest_AcrossAllExecuteOperations()
	{
		await using OdooTestHost host = OdooMock.Create()
			.On( HpVersion.ModelName, "get_recursive_dependency_entries_by_entries", new[] { 10 } )
			.On( HpVersion.ModelName, "get_recursive_dependency_versions", new[] { 100 } )
			.OnRows( HpEntry.ModelName, "related_browse",
				OdooRows.Version( 100, "part.txt", "abc"u8.ToArray(), wcn: @"root\part.txt" ) )
			.OnRows( HpVersion.ModelName, "read",
				OdooRows.Version( 100, "part.txt", "abc"u8.ToArray(), wcn: @"root\part.txt" ) )
			.OnRows( HpEntry.ModelName, "search_read",
				OdooRows.Entry( 10, "part.txt", 100, @"root\part.txt", OdooRows.M2O( 10, "me" ) ) )
			.On( "res.users", "has_group", true )
			.Host().WithNode();

		string localFile = host.WriteVaultText( "part.txt", "local" );
		DefaultPdmSessionContext strictSession = new( policy: PdmExecutionPolicy.HeadlessSafeDefault with { AllowDestructive = true } );
		PdmWorkflowService strictWf = new(
			new RecordingReporter(),
			resumeStore: host.ResumeStore,
			operationLock: strictSession.OperationLock,
			sessionContext: strictSession );

		// Missing digest when RequirePlanConfirmationToken == true -> PreconditionFailed on all 9 Execute* methods
		Assert.Equal( PdmErrorCode.PreconditionFailed,
			( await strictWf.ExecuteGetLatestAsync( new ExecuteGetLatestCommand( EntryIds: [ 10 ] ) ) ).Error?.Code );
		Assert.Equal( PdmErrorCode.PreconditionFailed,
			( await strictWf.ExecuteCheckoutAsync( new ExecuteCheckoutCommand( EntryIds: [ 10 ] ) ) ).Error?.Code );
		Assert.Equal( PdmErrorCode.PreconditionFailed,
			( await strictWf.ExecuteUnCheckoutAsync( new ExecuteUnCheckoutCommand( [ 10 ] ) ) ).Error?.Code );
		Assert.Equal( PdmErrorCode.PreconditionFailed,
			( await strictWf.ExecuteCommitAsync( new ExecuteCommitCommand( LocalPaths: [ localFile ] ) ) ).Error?.Code );
		Assert.Equal( PdmErrorCode.PreconditionFailed,
			( await strictWf.ExecuteLogicalDeleteAsync( new ExecuteLogicalDeleteCommand( [ 10 ] ) ) ).Error?.Code );
		Assert.Equal( PdmErrorCode.PreconditionFailed,
			( await strictWf.ExecuteRestoreDeletedAsync( new ExecuteRestoreCommand( EntryIds: [ 10 ] ) ) ).Error?.Code );
		Assert.Equal( PdmErrorCode.PreconditionFailed,
			( await strictWf.ExecutePermanentDeleteAsync( new ExecutePermanentDeleteCommand( [ 10 ], ConfirmPermanentDeletion: true ) ) ).Error?.Code );
		Assert.Equal( PdmErrorCode.PreconditionFailed,
			( await strictWf.ExecuteDownloadVersionsAsync( new ExecuteDownloadVersionsCommand( [ 100 ] ) ) ).Error?.Code );
		Assert.Equal( PdmErrorCode.PreconditionFailed,
			( await strictWf.ExecuteLocalDeleteAsync( new ExecuteLocalDeleteCommand( [ localFile ] ) ) ).Error?.Code );

		// Stale/wrong digest -> Conflict on all 9 Execute* methods (even without RequirePlanConfirmationToken)
		PdmWorkflowService normalWf = host.Workflow();
		const string badDigest = "0000000000000000000000000000000000000000000000000000000000000000";
		Assert.Equal( PdmErrorCode.Conflict,
			( await normalWf.ExecuteGetLatestAsync( new ExecuteGetLatestCommand( EntryIds: [ 10 ], ExpectedPlanDigest: badDigest ) ) ).Error?.Code );
		Assert.Equal( PdmErrorCode.Conflict,
			( await normalWf.ExecuteCheckoutAsync( new ExecuteCheckoutCommand( EntryIds: [ 10 ], ExpectedPlanDigest: badDigest ) ) ).Error?.Code );
		Assert.Equal( PdmErrorCode.Conflict,
			( await normalWf.ExecuteUnCheckoutAsync( new ExecuteUnCheckoutCommand( [ 10 ], ExpectedPlanDigest: badDigest ) ) ).Error?.Code );
		Assert.Equal( PdmErrorCode.Conflict,
			( await normalWf.ExecuteCommitAsync( new ExecuteCommitCommand( LocalPaths: [ localFile ], ExpectedPlanDigest: badDigest ) ) ).Error?.Code );
		Assert.Equal( PdmErrorCode.Conflict,
			( await normalWf.ExecuteLogicalDeleteAsync( new ExecuteLogicalDeleteCommand( [ 10 ], ExpectedPlanDigest: badDigest ) ) ).Error?.Code );
		Assert.Equal( PdmErrorCode.Conflict,
			( await normalWf.ExecuteRestoreDeletedAsync( new ExecuteRestoreCommand( EntryIds: [ 10 ], ExpectedPlanDigest: badDigest ) ) ).Error?.Code );
		Assert.Equal( PdmErrorCode.Conflict,
			( await normalWf.ExecutePermanentDeleteAsync( new ExecutePermanentDeleteCommand( [ 10 ], ConfirmPermanentDeletion: true, ExpectedPlanDigest: badDigest ) ) ).Error?.Code );
		Assert.Equal( PdmErrorCode.Conflict,
			( await normalWf.ExecuteDownloadVersionsAsync( new ExecuteDownloadVersionsCommand( [ 100 ], ExpectedPlanDigest: badDigest ) ) ).Error?.Code );
		Assert.Equal( PdmErrorCode.Conflict,
			( await normalWf.ExecuteLocalDeleteAsync( new ExecuteLocalDeleteCommand( [ localFile ], ExpectedPlanDigest: badDigest ) ) ).Error?.Code );
	}

	[Fact]
	public async Task ExecuteGetLatest_And_DownloadVersions_HonorOverwriteLocalModifiedAndConflictResolution()
	{
		byte[] vaultBytes = "vault-authoritative"u8.ToArray();
		await using OdooTestHost host = OdooMock.Create()
			.On( HpVersion.ModelName, "get_recursive_dependency_entries_by_entries", new[] { 15 } )
			.OnRows( HpEntry.ModelName, "related_browse",
				OdooRows.Version( 150, "doc.txt", vaultBytes, entryId: 15, wcn: @"root\doc.txt" ) )
			.On( HpVersion.ModelName, "read", call =>
			{
				bool wantsContents = call.FieldsJson.Contains( nameof( HpVersion.file_contents ), StringComparison.Ordinal );
				return new object[]
				{
					OdooRows.Version( 150, "doc.txt", vaultBytes, entryId: 15, wcn: @"root\doc.txt", includeContents: wantsContents ),
				};
			} )
			.OnRows( HpVersion.ModelName, "search_read" )
			.OnRows( HpEntry.ModelName, "search_read", new { id = 15, checkout_user = false, checkout_node = false } )
			.Host();

		string localPath = host.WriteVaultText( "doc.txt", "dirty-local" );
		PdmWorkflowService wf = host.Workflow();

		// WorkingFolder ConflictResolution.Fail refuses overwriting dirty local copy
		PdmResult<DownloadOutcomeDto> failRes = await wf.ExecuteDownloadVersionsAsync(
			new ExecuteDownloadVersionsCommand( [ 150 ], DownloadTargetKind.WorkingFolder, FileConflictResolution.Fail ) );
		Assert.False( failRes.IsSuccess );
		Assert.Equal( PdmErrorCode.Conflict, failRes.Error?.Code );
		Assert.Equal( "dirty-local", File.ReadAllText( localPath ) );

		// WorkingFolder ConflictResolution.Skip preserves dirty local copy without failing
		PdmResult<DownloadOutcomeDto> skipRes = await wf.ExecuteDownloadVersionsAsync(
			new ExecuteDownloadVersionsCommand( [ 150 ], DownloadTargetKind.WorkingFolder, FileConflictResolution.Skip ) );
		Assert.True( skipRes.IsSuccess, skipRes.Error?.Message );
		Assert.Equal( 0, skipRes.Value!.DownloadedCount );
		Assert.Equal( 1, skipRes.Value.SkippedCount );
		Assert.Equal( "dirty-local", File.ReadAllText( localPath ) );

		// ExecuteGetLatestCommand OverwriteLocalModified: true overwrites dirty local copy
		PdmResult<DownloadOutcomeDto> forceRes = await wf.ExecuteGetLatestAsync(
			new ExecuteGetLatestCommand( EntryIds: [ 15 ], OverwriteLocalModified: true ) );
		Assert.True( forceRes.IsSuccess, forceRes.Error?.Message );
		Assert.Equal( 1, forceRes.Value!.DownloadedCount );
		Assert.Equal( vaultBytes, File.ReadAllBytes( localPath ) );
	}

	[Fact]
	public async Task ExecuteUnCheckoutAsync_EnforcesWorkstationLock_FallsBackPerEntry_AndTracksExactRevertedCount()
	{
		byte[] v1Clean = "clean-bytes"u8.ToArray();
		byte[] v2Dirty = "remote-v2"u8.ToArray();
		await using OdooTestHost host = OdooMock.Create()
			.On( HpEntry.ModelName, "search_read", call =>
			{
				object[] all =
				[
					new { id = 1, name = "clean.txt", latest_version_id = OdooRows.M2O( 101, "clean.txt" ), windows_complete_name = @"root\clean.txt", checkout_user = OdooRows.M2O( 10, "me" ), checkout_node = OdooRows.M2O( 9, "MY-PC" ) },
					new { id = 2, name = "dirty.txt", latest_version_id = OdooRows.M2O( 102, "dirty.txt" ), windows_complete_name = @"root\dirty.txt", checkout_user = OdooRows.M2O( 10, "me" ), checkout_node = OdooRows.M2O( 9, "MY-PC" ) },
					new { id = 3, name = "other_pc.txt", latest_version_id = OdooRows.M2O( 103, "other_pc.txt" ), windows_complete_name = @"root\other_pc.txt", checkout_user = OdooRows.M2O( 10, "me" ), checkout_node = OdooRows.M2O( 77, "OTHER-PC" ) },
				];
				return call.DomainJson.Contains( "[3]", StringComparison.Ordinal ) ? new[] { all[ 2 ] } : all;
			} )
			.On( HpVersion.ModelName, "read", call =>
			{
				bool wantsContents = call.FieldsJson.Contains( nameof( HpVersion.file_contents ), StringComparison.Ordinal );
				return call.IntArrayArg( 5 ).Select( vid => vid switch
				{
					101 => OdooRows.Version( 101, "clean.txt", v1Clean, wcn: @"root\clean.txt", includeContents: wantsContents ),
					102 => OdooRows.Version( 102, "dirty.txt", v2Dirty, wcn: @"root\dirty.txt", includeContents: wantsContents ),
					_ => OdooRows.Version( 103, "other_pc.txt", v1Clean, wcn: @"root\other_pc.txt", includeContents: wantsContents ),
				} ).ToArray();
			} )
			.On( HpEntry.ModelName, "write", call => call.IntArrayArg( 5 ).Length > 1
				? JsonRpc.Error( "UserError", "batch rejected" )
				: true )
			.Host().WithNode( id: 9, name: "MY-PC" );

		host.WriteVaultBytes( "clean.txt", v1Clean );
		string dirtyPath = host.WriteVaultText( "dirty.txt", "modified-locally" );

		PdmWorkflowService wf = host.Workflow();
		// Normal undo checkout: entry 3 blocked by OTHER-PC; batch write fails -> per-entry fallback releases 1 & 2; only dirty.txt is reverted (RevertedFileCount == 1)
		PdmResult<UnCheckoutOutcomeDto> normal = await wf.ExecuteUnCheckoutAsync(
			new ExecuteUnCheckoutCommand( [ 1, 2, 3 ], IncludeDependencies: false, RevertLocalChanges: true, ForceOtherMachine: false ) );
		Assert.NotNull( normal.Value );
		Assert.Equal( [ 1, 2 ], normal.Value!.ReleasedEntryIds );
		Assert.Equal( 1, normal.Value.RevertedFileCount );
		Assert.Equal( 0, normal.Value.KeptModifiedCount );
		Assert.Equal( 1, normal.Value.FailedCount );
		Assert.Contains( normal.Value.ItemErrors!, e => e.Code == PdmErrorCode.Conflict && e.ItemKey == "3" );
		Assert.Equal( v2Dirty, File.ReadAllBytes( dirtyPath ) );

		// ForceOtherMachine: true allows releasing entry 3 held on OTHER-PC
		PdmResult<UnCheckoutOutcomeDto> forced = await wf.ExecuteUnCheckoutAsync(
			new ExecuteUnCheckoutCommand( [ 3 ], IncludeDependencies: false, RevertLocalChanges: false, ForceOtherMachine: true ) );
		Assert.True( forced.IsSuccess, forced.Error?.Message );
		Assert.Equal( [ 3 ], forced.Value!.ReleasedEntryIds );
		Assert.Equal( 0, forced.Value.FailedCount );
	}

	[Fact]
	public async Task EntryFileService_UnifiedTempPath_AndSafeExecuteMove_PreservesSourceAndRefusesConflictingOverwrite()
	{
		using ScopedOdooEnvironment env = new();
		byte[] v1Bytes = "vault-v1"u8.ToArray();
		HpVersion ver = TestKit.HpVer( 88, "bracket.txt", v1Bytes, wcn: @"root\Projects\Parts\bracket.txt", inline: true );
		EntryFileService files = new();

		string tempDir = await files.DownloadVersionAsync( ver, toTemp: true );
		string expectedTempPath = PdmPathHelpers.VersionTempFilePath( ver )!;
		Assert.Contains( Path.Combine( "versions", "88", "Projects", "Parts" ), expectedTempPath );
		Assert.Equal( Path.GetDirectoryName( expectedTempPath ), tempDir );
		Assert.True( File.Exists( expectedTempPath ) );

		// Create a conflicting local copy in the working folder
		string workingPath = env.WriteVaultText( "Projects/Parts/bracket.txt", "local-uncommitted-edit" );
		VersionMovePlan moveToWorking = files.PlanMove( ver, toTemp: false );
		Assert.Equal( expectedTempPath, moveToWorking.From.FullName );
		Assert.Equal( workingPath, moveToWorking.To.FullName );

		// Default ExecuteMoveAsync refuses to overwrite conflicting local file AND preserves temp source
		await files.ExecuteMoveAsync( ver, moveToWorking );
		Assert.Equal( "local-uncommitted-edit", File.ReadAllText( workingPath ) );
		Assert.True( File.Exists( expectedTempPath ) );

		// Explicit overwriteConflict: true copies atomically AND keeps temp source intact
		await files.ExecuteMoveAsync( ver, moveToWorking, overwriteConflict: true );
		Assert.Equal( v1Bytes, File.ReadAllBytes( workingPath ) );
		Assert.True( File.Exists( expectedTempPath ) );
		Assert.True( new FileInfo( workingPath ).IsReadOnly );
	}
}