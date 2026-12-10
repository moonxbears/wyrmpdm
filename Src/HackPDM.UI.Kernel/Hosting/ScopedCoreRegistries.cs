using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using HackPDM.Core.Application;
using HackPDM.Core.Configuration;
using HackPDM.Core.Contracts;
using HackPDM.Presentation.Configuration;
using HackPDM.Presentation.Contracts;
using HackPDM.Storage;

namespace HackPDM.UI.Kernel.Hosting;

/// <summary>Phase 0 owner-scoped <see cref="ISchemaRegistry"/> tracking resolver, schema, and recoverer revocations.</summary>
internal sealed class ScopedSchemaRegistry(
	ISettingsSchemaRegistry settingsSchemas,
	IWindowPresetRegistry windowPresets,
	PluginRegistrationScope scope ) : ISchemaRegistry
{
	public ISettingsSchemaRegistry SettingsSchemas { get; } = new ScopedSettingsSchemaRegistry( settingsSchemas, scope );
	public IWindowPresetRegistry WindowPresets { get; } = windowPresets;

	public void RegisterJsonTypeInfoResolver( IJsonTypeInfoResolver resolver )
	{
		ArgumentNullException.ThrowIfNull( resolver );
		JsonFileSettingsProvider.RegisterTypeInfoResolver( resolver );
		scope.Track( () => JsonFileSettingsProvider.UnregisterTypeInfoResolver( resolver ) );
	}

	public void RegisterUiConfigSectionRecoverer( string sectionName, Action<AppUiConfig, JsonElement> recover )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( sectionName );
		ArgumentNullException.ThrowIfNull( recover );
		string normalized = sectionName.Trim();
		AppSettingsStore.RegisterSectionRecoverer( normalized, recover );
		scope.Track( () => AppSettingsStore.UnregisterSectionRecoverer( normalized ) );
	}
}

internal sealed class ScopedSettingsSchemaRegistry(
	ISettingsSchemaRegistry inner,
	PluginRegistrationScope scope ) : ISettingsSchemaRegistry
{
	public void Add<T>( SettingsSectionDescriptor<T> descriptor ) where T : notnull
	{
		this.Add( ( ISettingsSectionDescriptor )descriptor );
	}

	public void Add( ISettingsSectionDescriptor descriptor )
	{
		inner.Add( descriptor );
		string key = descriptor.SectionKey;
		scope.Track( () => inner.Remove( key ) );
	}

	public void Replace<T>( string sectionKey, SettingsSectionDescriptor<T> replacement ) where T : notnull
	{
		this.Replace( sectionKey, ( ISettingsSectionDescriptor )replacement );
	}

	public void Replace( string sectionKey, ISettingsSectionDescriptor replacement )
	{
		bool hadPrevious = inner.TryGet( sectionKey, out ISettingsSectionDescriptor? previous );
		inner.Replace( sectionKey, replacement );
		if( hadPrevious && previous is not null ) {
			string newKey = replacement.SectionKey;
			scope.Track( () => inner.Replace( newKey, previous ) );
		}
	}

	public bool Remove( string sectionKey )
	{
		return inner.Remove( sectionKey );
	}

	public bool TryGet( string sectionKey, [MaybeNullWhen( false )] out ISettingsSectionDescriptor descriptor )
	{
		return inner.TryGet( sectionKey, out descriptor );
	}

	public bool TryGet<T>( string sectionKey, [MaybeNullWhen( false )] out SettingsSectionDescriptor<T> descriptor )
		where T : notnull
	{
		return inner.TryGet( sectionKey, out descriptor );
	}

	public IReadOnlyList<ISettingsSectionDescriptor> GetAll()
	{
		return inner.GetAll();
	}
}

internal sealed class ScopedWorkflowInterceptorRegistry(
	IPdmWorkflowInterceptorRegistry inner,
	PluginRegistrationScope scope ) : IPdmWorkflowInterceptorRegistry
{
	public void Add( IPdmWorkflowInterceptor interceptor )
	{
		inner.Add( interceptor );
		string id = interceptor.InterceptorId;
		scope.Track( () => inner.Remove( id ) );
	}

	public void Replace( string interceptorId, IPdmWorkflowInterceptor replacement )
	{
		bool hadPrev = inner.TryGet( interceptorId, out IPdmWorkflowInterceptor? prev );
		inner.Replace( interceptorId, replacement );
		if( hadPrev && prev is not null ) {
			string newId = replacement.InterceptorId;
			scope.Track( () => inner.Replace( newId, prev ) );
		}
	}

	public bool Remove( string interceptorId )
	{
		return inner.Remove( interceptorId );
	}

	public bool TryGet( string interceptorId, [MaybeNullWhen( false )] out IPdmWorkflowInterceptor interceptor )
	{
		return inner.TryGet( interceptorId, out interceptor );
	}

	public IReadOnlyList<IPdmWorkflowInterceptor> GetAll()
	{
		return inner.GetAll();
	}
}

internal sealed class ScopedReadInterceptorRegistry(
	IPdmReadInterceptorRegistry inner,
	PluginRegistrationScope scope ) : IPdmReadInterceptorRegistry
{
	public void Add( IPdmReadInterceptor interceptor )
	{
		inner.Add( interceptor );
		string id = interceptor.InterceptorId;
		scope.Track( () => inner.Remove( id ) );
	}

	public void Replace( string interceptorId, IPdmReadInterceptor replacement )
	{
		bool hadPrev = inner.TryGet( interceptorId, out IPdmReadInterceptor? prev );
		inner.Replace( interceptorId, replacement );
		if( hadPrev && prev is not null ) {
			string newId = replacement.InterceptorId;
			scope.Track( () => inner.Replace( newId, prev ) );
		}
	}

	public bool Remove( string interceptorId )
	{
		return inner.Remove( interceptorId );
	}

	public bool TryGet( string interceptorId, [MaybeNullWhen( false )] out IPdmReadInterceptor interceptor )
	{
		return inner.TryGet( interceptorId, out interceptor );
	}

	public IReadOnlyList<IPdmReadInterceptor> GetAll()
	{
		return inner.GetAll();
	}
}

internal sealed class ScopedPolicyEvaluatorRegistry(
	IPdmPolicyEvaluatorRegistry inner,
	PluginRegistrationScope scope ) : IPdmPolicyEvaluatorRegistry
{
	public void Add( IPdmPolicyEvaluator evaluator )
	{
		inner.Add( evaluator );
		string id = evaluator.PolicyId;
		scope.Track( () => inner.Remove( id ) );
	}

	public void Replace( string policyId, IPdmPolicyEvaluator replacement )
	{
		bool hadPrev = inner.TryGet( policyId, out IPdmPolicyEvaluator? prev );
		inner.Replace( policyId, replacement );
		if( hadPrev && prev is not null ) {
			string newId = replacement.PolicyId;
			scope.Track( () => inner.Replace( newId, prev ) );
		}
	}

	public bool Remove( string policyId )
	{
		return inner.Remove( policyId );
	}

	public bool TryGet( string policyId, [MaybeNullWhen( false )] out IPdmPolicyEvaluator evaluator )
	{
		return inner.TryGet( policyId, out evaluator );
	}

	public IReadOnlyList<IPdmPolicyEvaluator> GetAll()
	{
		return inner.GetAll();
	}
}

internal sealed class ScopedExtensibleOperationCatalog(
	IExtensibleOperationCatalog inner,
	PluginRegistrationScope scope ) : IExtensibleOperationCatalog
{
	public IReadOnlyList<OperationDescriptor> GetAll()
	{
		return inner.GetAll();
	}

	public bool TryGet( string name, out OperationDescriptor descriptor )
	{
		return inner.TryGet( name, out descriptor );
	}

	public void AddQuery( OperationDescriptor descriptor )
	{
		inner.AddQuery( descriptor );
		string opName = descriptor.Name;
		scope.Track( () => inner.RemoveQuery( opName ) );
	}

	public void ReplaceQuery( string operationName, OperationDescriptor replacement )
	{
		bool hadPrev = inner.TryGet( operationName, out OperationDescriptor? prev );
		inner.ReplaceQuery( operationName, replacement );
		if( hadPrev && prev is not null ) {
			string newName = replacement.Name;
			scope.Track( () => inner.ReplaceQuery( newName, prev ) );
		}
	}

	public bool RemoveQuery( string operationName )
	{
		return inner.RemoveQuery( operationName );
	}

	public IReadOnlyList<OperationDescriptor> GetQueryExtensions()
	{
		return inner.GetQueryExtensions();
	}

	public IReadOnlySet<string> GetMutationNames()
	{
		return inner.GetMutationNames();
	}
}

internal sealed class ScopedDocumentParserRegistry(
	IDocumentParserRegistry inner,
	PluginRegistrationScope scope ) : IDocumentParserRegistry
{
	public void Add( IDocumentMetadataParser parser )
	{
		inner.Add( parser );
		string id = parser.ParserId;
		scope.Track( () => inner.Remove( id ) );
	}

	public void Replace( string parserId, IDocumentMetadataParser replacement )
	{
		bool hadPrev = inner.TryGet( parserId, out IDocumentMetadataParser? prev );
		inner.Replace( parserId, replacement );
		if( hadPrev && prev is not null ) {
			string newId = replacement.ParserId;
			scope.Track( () => inner.Replace( newId, prev ) );
		}
	}

	public bool Remove( string parserId )
	{
		return inner.Remove( parserId );
	}

	public bool TryGet( string parserId, [MaybeNullWhen( false )] out IDocumentMetadataParser parser )
	{
		return inner.TryGet( parserId, out parser );
	}

	public IReadOnlyList<IDocumentMetadataParser> GetAll()
	{
		return inner.GetAll();
	}

	public IDocumentMetadataParser? Resolve( string filePath )
	{
		return inner.Resolve( filePath );
	}

	public IDocumentMetadataParser? Resolve( string filePath, ReadOnlySpan<byte> headerBytes )
	{
		return inner.Resolve( filePath, headerBytes );
	}
}

internal sealed class ScopedWatcherNoiseFilterRegistry(
	IWatcherNoiseFilterRegistry inner,
	PluginRegistrationScope scope ) : IWatcherNoiseFilterRegistry
{
	public void Add( IWatcherNoiseFilter filter )
	{
		inner.Add( filter );
		string id = filter.FilterId;
		scope.Track( () => inner.Remove( id ) );
	}

	public void Replace( string filterId, IWatcherNoiseFilter replacement )
	{
		bool hadPrev = inner.TryGet( filterId, out IWatcherNoiseFilter? prev );
		inner.Replace( filterId, replacement );
		if( hadPrev && prev is not null ) {
			string newId = replacement.FilterId;
			scope.Track( () => inner.Replace( newId, prev ) );
		}
	}

	public bool Remove( string filterId )
	{
		return inner.Remove( filterId );
	}

	public bool TryGet( string filterId, [MaybeNullWhen( false )] out IWatcherNoiseFilter filter )
	{
		return inner.TryGet( filterId, out filter );
	}

	public IReadOnlyList<IWatcherNoiseFilter> GetAll()
	{
		return inner.GetAll();
	}

	public bool IsNoise( string fullPath )
	{
		return inner.IsNoise( fullPath );
	}
}

internal sealed class ScopedPreviewValidatorRegistry(
	IPreviewValidatorRegistry inner,
	PluginRegistrationScope scope ) : IPreviewValidatorRegistry
{
	public void Add( IPreviewValidator validator )
	{
		inner.Add( validator );
		string id = validator.ValidatorId;
		scope.Track( () => inner.Remove( id ) );
	}

	public void Replace( string validatorId, IPreviewValidator replacement )
	{
		bool hadPrev = inner.TryGet( validatorId, out IPreviewValidator? prev );
		inner.Replace( validatorId, replacement );
		if( hadPrev && prev is not null ) {
			string newId = replacement.ValidatorId;
			scope.Track( () => inner.Replace( newId, prev ) );
		}
	}

	public bool Remove( string validatorId )
	{
		return inner.Remove( validatorId );
	}

	public bool TryGet( string validatorId, [MaybeNullWhen( false )] out IPreviewValidator validator )
	{
		return inner.TryGet( validatorId, out validator );
	}

	public IReadOnlyList<IPreviewValidator> GetAll()
	{
		return inner.GetAll();
	}

	public string? Validate( ReadOnlySpan<byte> bytes )
	{
		return inner.Validate( bytes );
	}
}