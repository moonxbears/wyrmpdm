using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Application;
using HackPDM.Core.Primitives;
using HackPDM.Core.SolidWorks;

namespace HackPDM.Core.Pdm;

/// <summary>
/// Priority-ordered registry of pure-managed <see cref="IDocumentMetadataParser"/> implementations,
/// pre-populated with SolidWorks CFBF parsing under <see cref="BuiltInSolidWorksParserId"/>.
/// </summary>
public sealed class DocumentParserRegistry : IDocumentParserRegistry
{
	public const string BuiltInSolidWorksParserId = SwFileReader.BuiltInParserId;
	private const int HeaderProbeByteCount = 64;

	private readonly CoreOrderedRegistry<IDocumentMetadataParser> _registry = new(
		static p => p.ParserId,
		static p => p.Priority,
		"Document parser" );

	/// <summary>Process-wide default document parser registry pre-registered with SolidWorks parsing.</summary>
	public static DocumentParserRegistry Default { get; } = new();

	public DocumentParserRegistry( bool registerDefaults = true )
	{
		if( registerDefaults )
			this._registry.Add( new BuiltInSolidWorksDocumentParser() );
	}

	public void Add( IDocumentMetadataParser parser )
	{
		this._registry.Add( parser );
	}

	public void Replace( string parserId, IDocumentMetadataParser replacement )
	{
		this._registry.Replace( parserId, replacement );
	}

	public bool Remove( string parserId )
	{
		return this._registry.Remove( parserId );
	}

	public bool TryGet( string parserId, [MaybeNullWhen( false )] out IDocumentMetadataParser parser )
	{
		return this._registry.TryGet( parserId, out parser );
	}

	public IReadOnlyList<IDocumentMetadataParser> GetAll()
	{
		return this._registry.GetAll();
	}

	public IDocumentMetadataParser? Resolve( string filePath )
	{
		if( string.IsNullOrWhiteSpace( filePath ) )
			return null;

		Span<byte> header = stackalloc byte[ HeaderProbeByteCount ];
		int read = TryReadHeader( filePath, header );
		return this.Resolve( filePath, header[ ..read ] );
	}

	public IDocumentMetadataParser? Resolve( string filePath, ReadOnlySpan<byte> headerBytes )
	{
		if( string.IsNullOrWhiteSpace( filePath ) )
			return null;

		IReadOnlyList<IDocumentMetadataParser> parsers = this._registry.GetAll();
		for( int i = 0; i < parsers.Count; i++ ) {
			IDocumentMetadataParser candidate = parsers[ i ];
			if( candidate.CanHandle( filePath, headerBytes ) )
				return candidate;
		}
		return null;
	}

	internal static bool IsBuiltInSolidWorksParser( IDocumentMetadataParser? parser )
	{
		return parser is BuiltInSolidWorksDocumentParser or SwFileReader;
	}

	private static int TryReadHeader( string filePath, Span<byte> destination )
	{
		try {
			if( !File.Exists( filePath ) )
				return 0;

			using FileStream stream = new(
				filePath,
				FileMode.Open,
				FileAccess.Read,
				FileShare.ReadWrite | FileShare.Delete );
			return stream.Read( destination );
		} catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException ) {
			return 0;
		}
	}

	private sealed class BuiltInSolidWorksDocumentParser : IDocumentMetadataParser
	{
		public string ParserId => BuiltInSolidWorksParserId;
		public int Priority => 100;

		public bool CanHandle( string filePath, ReadOnlySpan<byte> headerBytes )
		{
			_ = headerBytes;
			return SwDocumentTypes.IsSolidWorks( filePath );
		}

		public Task<IReadOnlyList<string>> ReadDependenciesAsync( string filePath, CancellationToken ct )
		{
			ArgumentException.ThrowIfNullOrWhiteSpace( filePath );
			ct.ThrowIfCancellationRequested();

			ISwDocumentReader? reader = SolidWorksUtil.DocMgr;
			if( reader is SwFileReader swReader )
				return swReader.ReadDependenciesAsync( filePath, ct );

			List<string[]>? pairs = reader?.GetDependencies( filePath, noInterrupt: false );
			if( pairs is not { Count: > 0 } )
				return Task.FromResult<IReadOnlyList<string>>( [] );

			string[] deps = new string[ pairs.Count ];
			for( int i = 0; i < pairs.Count; i++ )
				deps[ i ] = pairs[ i ][ 1 ];
			return Task.FromResult<IReadOnlyList<string>>( deps );
		}

		public Task<IReadOnlyDictionary<string, string>> ReadPropertiesAsync( string filePath, CancellationToken ct )
		{
			ArgumentException.ThrowIfNullOrWhiteSpace( filePath );
			ct.ThrowIfCancellationRequested();

			ISwDocumentReader? reader = SolidWorksUtil.DocMgr;
			if( reader is SwFileReader swReader )
				return swReader.ReadPropertiesAsync( filePath, ct );

			List<Tuple<string, string, string, object>>? raw = reader?.GetProperties( filePath );
			Dictionary<string, string> props = new( StringComparer.OrdinalIgnoreCase );
			if( raw is not { Count: > 0 } )
				return Task.FromResult<IReadOnlyDictionary<string, string>>( props );

			foreach( Tuple<string, string, string, object> item in raw ) {
				ct.ThrowIfCancellationRequested();
				string key = string.IsNullOrEmpty( item.Item1 ) ? item.Item2 : $"{item.Item1}:{item.Item2}";
				string value = Convert.ToString( item.Item4, CultureInfo.InvariantCulture ) ?? string.Empty;
				props[ key ] = value;
			}
			return Task.FromResult<IReadOnlyDictionary<string, string>>( props );
		}

		public Task<byte[]?> ExtractPreviewBytesAsync( string filePath, CancellationToken ct )
		{
			ArgumentException.ThrowIfNullOrWhiteSpace( filePath );
			ct.ThrowIfCancellationRequested();

			ISwDocumentReader? reader = SolidWorksUtil.DocMgr;
			if( reader is SwFileReader swReader )
				return swReader.ExtractPreviewBytesAsync( filePath, ct );

			return Task.FromResult( reader?.GetPreviewPng( filePath ) );
		}
	}
}