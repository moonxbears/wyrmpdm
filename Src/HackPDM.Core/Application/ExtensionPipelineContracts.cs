using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

namespace HackPDM.Core.Application;

/// <summary>Core-hosted parser pipeline unifying SolidWorks CFBF and external plugin CAD/document formats (zero COM/Interop).</summary>
public interface IDocumentMetadataParser
{
	string ParserId { get; }
	int Priority { get; }
	bool CanHandle( string filePath, ReadOnlySpan<byte> headerBytes );
	Task<IReadOnlyList<string>> ReadDependenciesAsync( string filePath, CancellationToken ct );
	Task<IReadOnlyDictionary<string, string>> ReadPropertiesAsync( string filePath, CancellationToken ct );
	Task<byte[]?> ExtractPreviewBytesAsync( string filePath, CancellationToken ct );
}

/// <summary>Priority-ordered registry of <see cref="IDocumentMetadataParser"/> implementations.</summary>
public interface IDocumentParserRegistry
{
	void Add( IDocumentMetadataParser parser );
	void Replace( string parserId, IDocumentMetadataParser replacement );
	bool Remove( string parserId );
	bool TryGet( string parserId, [MaybeNullWhen( false )] out IDocumentMetadataParser parser );
	IReadOnlyList<IDocumentMetadataParser> GetAll();
	IDocumentMetadataParser? Resolve( string filePath );
	IDocumentMetadataParser? Resolve( string filePath, ReadOnlySpan<byte> headerBytes );
}

/// <summary>Predicate determining whether a local filesystem path should be ignored as editor/OS noise.</summary>
public interface IWatcherNoiseFilter
{
	string FilterId { get; }
	int Priority { get; }
	bool IsNoise( string fullPath );
}

/// <summary>Priority-ordered registry of <see cref="IWatcherNoiseFilter"/> predicates used by <c>LocalFileWatcher</c>.</summary>
public interface IWatcherNoiseFilterRegistry
{
	void Add( IWatcherNoiseFilter filter );
	void Replace( string filterId, IWatcherNoiseFilter replacement );
	bool Remove( string filterId );
	bool TryGet( string filterId, [MaybeNullWhen( false )] out IWatcherNoiseFilter filter );
	IReadOnlyList<IWatcherNoiseFilter> GetAll();
	bool IsNoise( string fullPath );
}

/// <summary>Validates preview payloads before upload or rendering.</summary>
public interface IPreviewValidator
{
	string ValidatorId { get; }
	int Priority { get; }
	string? Validate( ReadOnlySpan<byte> bytes );
}

/// <summary>Priority-ordered registry of <see cref="IPreviewValidator"/> rules.</summary>
public interface IPreviewValidatorRegistry
{
	void Add( IPreviewValidator validator );
	void Replace( string validatorId, IPreviewValidator replacement );
	bool Remove( string validatorId );
	bool TryGet( string validatorId, [MaybeNullWhen( false )] out IPreviewValidator validator );
	IReadOnlyList<IPreviewValidator> GetAll();
	string? Validate( ReadOnlySpan<byte> bytes );
}