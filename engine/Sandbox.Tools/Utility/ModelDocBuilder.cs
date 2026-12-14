using System;
using System.IO;
using Sandbox.ModelDoc.Document;
using Sandbox.ModelDoc.Editing;

namespace Editor;

/// <summary>
/// Builds a new model source (vmdl) for the "Create Model" dialogs. Uses the native ModelDoc service where it is built
/// (Windows) and the managed ModelDoc document everywhere else, so both paths share the dialogs' logic.
/// </summary>
internal abstract class ModelDocBuilder : IDisposable
{
	public static ModelDocBuilder Create() => EditorUtility.HasNativeModelDoc
		? NativeModelDocBuilder.TryCreate() ?? (ModelDocBuilder)new ManagedModelDocBuilder()
		: new ManagedModelDocBuilder();

	/// <summary>Adds the meshes of a source file, splitting _lod, _col/_phys and _hull meshes like ModelDoc's import.</summary>
	public abstract void InitFromMesh( string meshPath );

	/// <summary>A negative LOD adds a plain render mesh.</summary>
	public abstract void AddRenderMeshFile( string meshPath, int lod );
	public abstract void AddPhysicsMeshFile( string meshPath );
	public abstract void AddPhysicsHullFile( string meshPath );
	public abstract void AddPhysicsHullFromRender();
	public abstract void AddPhysicsMeshFromRender();
	public abstract void SetImportScale( float scale );

	/// <summary>A default material group overriding every material; null uses the placeholder material.</summary>
	public abstract void AddDefaultMaterialGroup( string globalMaterial );

	/// <summary>The material slots of the meshes added so far, "name.vmat".</summary>
	public abstract IReadOnlyList<string> GetInputMaterials();

	/// <summary>Finds or adds the default material group, turns off its global override and returns a remap function: slot, material -> added.</summary>
	public abstract Func<string, string, bool> BeginMaterialRemaps();

	public abstract void Save( string path );

	public virtual void Dispose() { }
}

internal sealed class NativeModelDocBuilder : ModelDocBuilder
{
	private CModelDoc _document;
	private CModelDocDefaultMaterialGroup _group;

	private NativeModelDocBuilder( CModelDoc document ) => _document = document;

	public static NativeModelDocBuilder TryCreate()
	{
		if ( !EditorUtility.EnsureModelDocService() )
			return null;

		var document = CModelDoc.Create();
		return document.IsNull ? null : new NativeModelDocBuilder( document );
	}

	public override void InitFromMesh( string meshPath ) => g_pModelDocUtils.InitFromMesh( _document, meshPath );
	public override void AddRenderMeshFile( string meshPath, int lod ) => _document.AddRenderMeshFile( meshPath, lod );
	public override void AddPhysicsMeshFile( string meshPath ) => _document.AddPhysicsMeshFile( meshPath );
	public override void AddPhysicsHullFile( string meshPath ) => _document.AddPhysicsHullFile( meshPath );
	public override void AddPhysicsHullFromRender() => _document.AddPhysicsHullFromRender();
	public override void AddPhysicsMeshFromRender() => _document.AddPhysicsMeshFromRender();
	public override void SetImportScale( float scale ) => _document.SetImportScale( scale );
	public override void AddDefaultMaterialGroup( string globalMaterial ) => _document.AddDefaultMaterialGroup( globalMaterial );

	public override IReadOnlyList<string> GetInputMaterials() =>
		_document.GetInputMaterials()?.Split( '\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ) ?? [];

	public override Func<string, string, bool> BeginMaterialRemaps()
	{
		_group = _document.FindOrCreateDefaultMaterialGroup();
		if ( !_group.IsValid )
			return null;

		_group.SetHasGlobalDefault( false );
		return ( slot, material ) =>
		{
			if ( _group.FindReplacementIndex( slot ) != -1 )
				return false;

			_group.AddRemap( slot, material );
			return true;
		};
	}

	public override void Save( string path ) => _document.SaveToFile( path );

	public override void Dispose()
	{
		if ( !_document.IsNull )
			_document.DeleteThis();

		_document = default;
	}
}

internal sealed class ManagedModelDocBuilder : ModelDocBuilder
{
	private const string PlaceholderMaterial = "materials/default.vmat";

	private readonly ModelDocDocument _document = ModelDocDocument.CreateEmpty();
	private readonly List<string> _meshPaths = new();

	private ModelDocNode List( string className ) => ModelDocEditorOperations.GetOrCreateList( _document, className );

	private ModelDocNode AddFile( string className, string listClass, string meshPath )
	{
		_meshPaths.Add( meshPath );
		var node = _document.CreateNode( className, List( listClass ) );
		node.SetMember( "filename", new Kv3StringValue( meshPath.Replace( '\\', '/' ) ) );
		return node;
	}

	public override void InitFromMesh( string meshPath )
	{
		_meshPaths.Add( meshPath );
		ModelDocEditorOperations.InitFromMesh( _document, meshPath, EditorUtility.GetSourceMeshNames( meshPath ) );

		// The editor's import adds a placeholder material group; the dialogs add their own
		foreach ( var group in _document.RootNode.SelfAndDescendants().Where( x => x.ClassName == "DefaultMaterialGroup" ).ToList() )
			group.Remove();
	}

	public override void AddRenderMeshFile( string meshPath, int lod )
	{
		var node = AddFile( "RenderMeshFile", "RenderMeshList", meshPath );
		if ( lod < 0 )
			return;

		node.Rename( $"LOD{lod}" );
		var group = _document.CreateNode( "LODGroup", List( "LODGroupList" ) );
		group.SetMember( "switch_threshold", new Kv3DoubleValue( lod * 50.0 ) );
		group.SetMember( "meshes", new Kv3ArrayValue( [new Kv3StringValue( $"LOD{lod}" )] ) );
	}

	public override void AddPhysicsMeshFile( string meshPath ) => AddFile( "PhysicsMeshFile", "PhysicsShapeList", meshPath );
	public override void AddPhysicsHullFile( string meshPath ) => AddFile( "PhysicsHullFile", "PhysicsShapeList", meshPath );
	public override void AddPhysicsHullFromRender() => _document.CreateNode( "PhysicsHullFromRender", List( "PhysicsShapeList" ) );
	public override void AddPhysicsMeshFromRender() => _document.CreateNode( "PhysicsMeshFromRender", List( "PhysicsShapeList" ) );

	public override void SetImportScale( float scale )
	{
		foreach ( var node in _document.RootNode.SelfAndDescendants() )
		{
			if ( node.TryGetMember( "filename", out _ ) && node.TryGetMember( "import_scale", out _ ) )
				node.SetMember( "import_scale", new Kv3DoubleValue( scale ) );
		}
	}

	public override void AddDefaultMaterialGroup( string globalMaterial )
	{
		var group = _document.CreateNode( "DefaultMaterialGroup", List( "MaterialGroupList" ) );
		group.SetMember( "use_global_default", new Kv3BooleanValue( true ) );
		group.SetMember( "global_default_material", new Kv3StringValue( string.IsNullOrWhiteSpace( globalMaterial ) ? PlaceholderMaterial : globalMaterial ) );
	}

	public override IReadOnlyList<string> GetInputMaterials()
	{
		var materials = new List<string>();
		foreach ( var path in _meshPaths.Distinct( StringComparer.OrdinalIgnoreCase ) )
		{
			foreach ( var material in EditorUtility.ReadSourceScene( path )?.Materials ?? [] )
			{
				if ( !materials.Contains( material, StringComparer.OrdinalIgnoreCase ) )
					materials.Add( material );
			}
		}

		return materials;
	}

	public override Func<string, string, bool> BeginMaterialRemaps()
	{
		var group = _document.RootNode.SelfAndDescendants().FirstOrDefault( x => x.ClassName == "DefaultMaterialGroup" )
			?? _document.CreateNode( "DefaultMaterialGroup", List( "MaterialGroupList" ) );

		group.SetMember( "use_global_default", new Kv3BooleanValue( false ) );

		return ( slot, material ) =>
		{
			var remaps = group.TryGetMember( "remaps", out var value ) && value is Kv3ArrayValue array ? (Kv3ArrayValue)array.Clone() : new Kv3ArrayValue();
			foreach ( var existing in remaps.Values.OfType<Kv3ObjectValue>() )
			{
				if ( existing.Find( "from" )?.Value is Kv3StringValue from && string.Equals( from.Value, slot, StringComparison.OrdinalIgnoreCase ) )
					return false;
			}

			var remap = new Kv3ObjectValue();
			remap.Members.Add( new Kv3Member( "from", new Kv3StringValue( slot ) ) );
			remap.Members.Add( new Kv3Member( "to", new Kv3StringValue( material ) ) );
			remaps.Values.Add( remap );
			group.SetMember( "remaps", remaps );
			return true;
		};
	}

	public override void Save( string path )
	{
		var directory = Path.GetDirectoryName( Path.GetFullPath( path ) );
		if ( !string.IsNullOrEmpty( directory ) )
			Directory.CreateDirectory( directory );

		_document.Save( path );
	}
}
