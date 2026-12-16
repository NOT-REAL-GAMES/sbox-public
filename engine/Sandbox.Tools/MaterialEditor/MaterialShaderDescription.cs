using Borealis.Slang;
using Borealis.Source2.Shaders;
using System;
using System.Globalization;
using System.IO;

namespace Editor;

/// <summary>
/// What a material editor shows for a shader in one feature state: its features and their rules, and the variables a
/// material can set (input textures and parameters) with their groups, defaults and ranges. Read from the shader's module
/// as the material compiler reads it (<see cref="SlangMaterialCompiler"/>), so what the editor offers is what a compile uses.
/// </summary>
public sealed class MaterialShaderDescription
{
	/// <summary>A feature (<c>F_TRANSLUCENT</c>): its range, the group it's listed in and the names of its values.</summary>
	public sealed class Feature
	{
		public string Name { get; init; }
		public int Min { get; init; }
		public int Max { get; init; }
		public string Group { get; init; }

		/// <summary>A name per value from <see cref="Min"/> up; empty for a checkbox.</summary>
		public IReadOnlyList<string> ValueNames { get; init; } = [];

		/// <summary>One the shader keeps for old materials and doesn't list.</summary>
		public bool Hidden { get; init; }
	}

	/// <summary>
	/// A rule between features: <c>Allow</c> lets at most <see cref="Count"/> of its features be set; <c>Requires</c> and
	/// <c>ChildOf</c> let the first be set only while <see cref="Count"/> of the rest are.
	/// </summary>
	public sealed class Rule
	{
		public string Kind { get; init; }
		public int Count { get; init; }

		/// <summary>Each feature with the value the rule matches, -1 for any value but 0.</summary>
		public IReadOnlyList<(string Feature, int Value)> Features { get; init; } = [];
		public string Message { get; init; }
	}

	public enum VariableKind
	{
		/// <summary>An input texture: an image file, or a colour written as a vector.</summary>
		Texture,
		Bool,
		Int,
		Float,
		/// <summary>A vector of <see cref="Variable.Components"/> floats.</summary>
		Vector,
		/// <summary>A vector shown as a colour.</summary>
		Color,
	}

	/// <summary>A variable a material sets by name (<c>g_flMetalness "0.5"</c>, <c>TextureColor "x.png"</c>).</summary>
	public sealed class Variable
	{
		public string Name { get; init; }
		public VariableKind Kind { get; init; }

		/// <summary>How many components a vector or colour has.</summary>
		public int Components { get; init; } = 1;

		/// <summary>The group's name, without the sort keys the shader gives it.</summary>
		public string Group { get; init; }
		public int GroupOrder { get; init; }
		public int Order { get; init; }
		public float Step { get; init; }
		public Vector4 Default { get; init; }
		public bool HasRange { get; init; }
		public Vector4 Min { get; init; }
		public Vector4 Max { get; init; }

		/// <summary>The file name ending an input texture is matched by (<c>color</c> for <c>x_color.png</c>).</summary>
		public string TextureEnding { get; init; }

		/// <summary>The image an input texture uses when the material names none.</summary>
		public string DefaultTexture { get; init; }
	}

	/// <summary>The shader described, as a material names it (<c>shaders/standard.shader</c>).</summary>
	public string Shader { get; private init; }

	/// <summary>Why the shader couldn't be described; null when it was.</summary>
	public string Error { get; private init; }

	public IReadOnlyList<Feature> Features { get; private init; } = [];
	public IReadOnlyList<Rule> Rules { get; private init; } = [];
	public IReadOnlyList<Variable> Variables { get; private init; } = [];

	/// <summary>The feature values asked for after the shader's rules: what the variables were read with.</summary>
	public IReadOnlyDictionary<string, int> AppliedFeatures { get; private init; } = new Dictionary<string, int>();

	/// <summary>
	/// Describe <paramref name="shader"/> (as a material names it) for these feature values. <paramref name="materialPath"/>
	/// is the absolute path of the material asking, whose own content folder is looked in first. Never null: a shader that
	/// can't be found or read has <see cref="Error"/> set and nothing else.
	/// </summary>
	public static MaterialShaderDescription Describe( string shader, IReadOnlyDictionary<string, int> features, string materialPath = null )
	{
		features ??= new Dictionary<string, int>();
		var name = MaterialCompile.ShaderName( shader );
		if ( name is null ) return new MaterialShaderDescription { Shader = shader, Error = "The material names no shader." };

		try
		{
			var roots = Roots( materialPath );
			if ( (SlangMaterialCompiler.ModuleOnly( name, roots ) ?? SlangMaterialCompiler.VfxSource( name, roots )) is not var (modulePath, standsFor) )
				return new MaterialShaderDescription { Shader = name, Error = $"Cannot find the shader \"{name}\"." };

			if ( ShaderFormat.IsVfxSourceFile( modulePath ) && PassConverter.Refuse( File.ReadAllText( modulePath ) ) is { } refused )
				return new MaterialShaderDescription { Shader = name, Error = $"The shader \"{standsFor}\" can't be read: {refused}" };

			var (module, _) = SlangMaterialCompiler.Module( modulePath, roots );
			var applied = FeatureRuleCompiler.Read( module ).Apply( features );
			return Parse( name, MaterialEditorDescription.Describe( module, features ), applied );
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or FormatException )
		{
			return new MaterialShaderDescription { Shader = name, Error = $"Couldn't read the shader \"{name}\": {e.Message}" };
		}
	}

	/// <summary>
	/// Whether a material at <paramref name="materialPath"/> could name <paramref name="shader"/>: its source is where
	/// the material compiler looks for it. Cheap: nothing is read.
	/// </summary>
	public static bool CanFind( string shader, string materialPath = null )
	{
		if ( MaterialCompile.ShaderName( shader ) is not { } name ) return false;

		try
		{
			var roots = Roots( materialPath );
			return (SlangMaterialCompiler.ModuleOnly( name, roots ) ?? SlangMaterialCompiler.VfxSource( name, roots )) is not null;
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException or ArgumentException )
		{
			return false;
		}
	}

	/// <summary>
	/// The content folders a material's shader is looked for in, as the material compiler orders them: the material's own
	/// first (whether or not it's an active project's), then the active projects', then the engine's core.
	/// </summary>
	static List<string> Roots( string materialPath )
	{
		var roots = new List<string>();

		if ( !string.IsNullOrEmpty( materialPath ) && AssetSystem.FindByPath( materialPath ) is { AbsolutePath: { Length: > 0 } absolute, RelativePath: { Length: > 0 } relative } )
		{
			absolute = absolute.Replace( '\\', '/' );
			relative = relative.Replace( '\\', '/' );
			if ( absolute.EndsWith( relative, StringComparison.OrdinalIgnoreCase ) && absolute.Length > relative.Length ) roots.Add( absolute[..^relative.Length] );
		}

		foreach ( var folder in Project.All.Where( p => p.Active && p.HasAssetsPath() ).Select( p => p.GetAssetsPath() ) )
			if ( !roots.Exists( r => SameFolder( r, folder ) ) ) roots.Add( folder );

		if ( EngineFileSystem.Root?.GetFullPath( "/core" ) is { } core && !roots.Exists( r => SameFolder( r, core ) ) ) roots.Add( core );
		return roots;
	}

	static bool SameFolder( string a, string b ) => Path.GetFullPath( a ).TrimEnd( '/', '\\' ).Equals( Path.GetFullPath( b ).TrimEnd( '/', '\\' ), StringComparison.OrdinalIgnoreCase );

	/// <summary>The records <see cref="MaterialEditorDescription.Describe"/> writes, a line each with its fields by tabs.</summary>
	static MaterialShaderDescription Parse( string shader, string text, IReadOnlyDictionary<string, int> applied )
	{
		var features = new List<Feature>();
		var rules = new List<Rule>();
		var variables = new List<Variable>();

		foreach ( var line in text.Split( '\n', StringSplitOptions.RemoveEmptyEntries ) )
		{
			var parts = line.Split( '\t' );
			if ( parts.Length < 2 ) continue;

			var fields = new Dictionary<string, string>( StringComparer.Ordinal );
			foreach ( var part in parts.Skip( 2 ) )
			{
				var equals = part.IndexOf( '=' );
				if ( equals > 0 ) fields[part[..equals]] = part[(equals + 1)..];
			}

			string Field( string key ) => fields.TryGetValue( key, out var value ) ? value : "";

			switch ( parts[0] )
			{
				case "feature":
					features.Add( new Feature
					{
						Name = parts[1],
						Min = Int( Field( "min" ) ),
						Max = Int( Field( "max" ) ),
						Group = Field( "group" ),
						ValueNames = Field( "strings" ).Split( '|', StringSplitOptions.RemoveEmptyEntries ),
						Hidden = Field( "hidden" ) == "1",
					} );
					break;

				case "rule":
					// "Allow1 F_A=-1 F_B=2"
					var words = parts[1].Split( ' ', StringSplitOptions.RemoveEmptyEntries );
					if ( words.Length < 2 ) break;
					var kind = words[0].TrimEnd( '0', '1', '2', '3', '4', '5', '6', '7', '8', '9' );
					rules.Add( new Rule
					{
						Kind = kind,
						Count = words[0].Length > kind.Length ? Int( words[0][kind.Length..] ) : 1,
						Features = [.. words.Skip( 1 ).Select( w => w.Split( '=' ) ).Where( w => w.Length == 2 ).Select( w => (w[0], Int( w[1] )) )],
						Message = Field( "message" ),
					} );
					break;

				case "variable":
					variables.Add( ParseVariable( parts[1], Field ) );
					break;
			}
		}

		return new MaterialShaderDescription { Shader = shader, Features = features, Rules = rules, Variables = variables, AppliedFeatures = applied };
	}

	static Variable ParseVariable( string name, Func<string, string> field )
	{
		var type = field( "type" );
		var ui = field( "ui" );
		var components = type.Length > 0 && char.IsDigit( type[^1] ) ? type[^1] - '0' : 1;

		var kind = type.StartsWith( "sampler", StringComparison.Ordinal ) ? VariableKind.Texture
			: ui == "Color" ? VariableKind.Color
			: components > 1 ? VariableKind.Vector
			: type.StartsWith( "bool", StringComparison.Ordinal ) || ui == "CheckBox" ? VariableKind.Bool
			: type.StartsWith( "float", StringComparison.Ordinal ) ? VariableKind.Float
			: VariableKind.Int;

		var min = Floats( field( "fmin" ) );
		var max = Floats( field( "fmax" ) );
		var (group, groupOrder, order) = ParseGroup( field( "group" ) );

		return new Variable
		{
			Name = name,
			Kind = kind,
			Components = components,
			Group = group,
			GroupOrder = groupOrder,
			Order = order,
			Step = Float( field( "step" ) ),
			Default = Floats( field( "fdefault" ) ),
			// Unbounded is written as vfx's widest bounds
			HasRange = kind != VariableKind.Texture && min.x > -1e8f && max.x < 1e8f,
			Min = min,
			Max = max,
			TextureEnding = field( "ending" ),
			DefaultTexture = field( "file" ),
		};
	}

	/// <summary>
	/// A UI group as shaders write it: <c>Color,10/20</c> is the group Color sorted by 10 with this variable at 20 in it.
	/// Either number may be missing; a group between slashes is a sub group, shown as part of the name.
	/// </summary>
	static (string Group, int GroupOrder, int Order) ParseGroup( string text )
	{
		if ( string.IsNullOrWhiteSpace( text ) ) return ("", int.MaxValue, int.MaxValue);

		var names = new List<string>();
		int groupOrder = int.MaxValue, order = int.MaxValue;
		var segments = text.Split( '/' );
		for ( int i = 0; i < segments.Length; i++ )
		{
			var segment = segments[i].Trim();
			if ( i > 0 && int.TryParse( segment, NumberStyles.Integer, CultureInfo.InvariantCulture, out var position ) )
			{
				order = position;
				continue;
			}

			var comma = segment.LastIndexOf( ',' );
			if ( comma >= 0 && int.TryParse( segment[(comma + 1)..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sort ) )
			{
				if ( i == 0 ) groupOrder = sort;
				segment = segment[..comma].Trim();
			}

			if ( segment.Length > 0 ) names.Add( segment );
		}

		return (string.Join( " / ", names ), groupOrder, order);
	}

	static int Int( string text ) => int.TryParse( text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value ) ? value : 0;

	static float Float( string text ) => float.TryParse( text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value ) ? value : 0;

	static Vector4 Floats( string text )
	{
		var parts = text.Split( ' ', StringSplitOptions.RemoveEmptyEntries );
		float At( int i ) => i < parts.Length ? Float( parts[i] ) : 0;
		return new Vector4( At( 0 ), At( 1 ), At( 2 ), At( 3 ) );
	}
}
