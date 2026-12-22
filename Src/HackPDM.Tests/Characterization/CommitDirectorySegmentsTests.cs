using HackPDM.Tests.Integration;

namespace HackPDM.Tests.Characterization;

/// <summary>Which server directories a local file belongs in (no server needed).</summary>
[Collection( SharedStateCollection.Name )]
public class CommitDirectorySegmentsTests
{
	[Fact]
	public void FileInSubfolders_GivesEachFolder()
	{
		using var pwa = new PwaScope( create: true );
		var hack = new HackFile( Path.Combine( pwa.Absolute, "Projects", "Parts", "bracket.txt" ) );
		Assert.Equal( [ "Projects", "Parts" ], CommitOperations.DirectorySegments( hack ).Cast<string>() );
	}

	[Fact]
	public void FileAtTheTop_GivesNoFolders()
	{
		using var pwa = new PwaScope( create: true );
		var hack = new HackFile( Path.Combine( pwa.Absolute, "readme.txt" ) );
		Assert.Empty( CommitOperations.DirectorySegments( hack ) );
	}

	[Fact]
	public void FileOutsideTheWorkingFolder_ThrowsInvalidOperationException()
	{
		using var pwa = new PwaScope( create: true );
		var hack = new HackFile( Path.Combine( Path.GetTempPath(), "elsewhere", "x.txt" ) );
		Assert.Throws<InvalidOperationException>( () => CommitOperations.DirectorySegments( hack ) );
	}

	[Fact]
	public void UnsetWorkingFolder_ThrowsInvalidOperationException()
	{
		using var pwa = new PwaScope( create: true );
		var hack = new HackFile( Path.Combine( pwa.Absolute, "readme.txt" ) );
		string previous = HackDefaults.Instance.PwaPathAbsolute;
		try
		{
			HackDefaults.Instance.PwaPathAbsolute = "";
			Assert.Throws<InvalidOperationException>( () => CommitOperations.DirectorySegments( hack ) );
		}
		finally
		{
			HackDefaults.Instance.PwaPathAbsolute = previous;
		}
	}

	[Fact]
	public void SymlinkEscapeDirectory_ThrowsInvalidOperationException()
	{
		using var pwa = new PwaScope( create: true );
		string outsideDir = Path.Combine( Path.GetTempPath(), $"hackpdm-commit-outside-{Guid.NewGuid():N}" );
		string escapeLink = Path.Combine( pwa.Absolute, "EscapeDir" );
		Directory.CreateDirectory( outsideDir );
		try
		{
			try
			{
				Directory.CreateSymbolicLink( escapeLink, outsideDir );
			}
			catch
			{
				return;
			}

			var hack = new HackFile
			{
				Name = "x.txt",
				DirectoryName = escapeLink,
				FullPath = Path.Combine( escapeLink, "x.txt" ),
			};
			Assert.Throws<InvalidOperationException>( () => CommitOperations.DirectorySegments( hack ) );
		}
		finally
		{
			try { if( Directory.Exists( outsideDir ) ) Directory.Delete( outsideDir, recursive: true ); } catch { }
		}
	}
}
