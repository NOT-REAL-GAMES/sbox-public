using System.Globalization;
using System.Text;

namespace Editor.MaterialEditor;

/// <summary>
/// A material's source (<c>.vmat</c>): KeyValues text, <c>Layer0 { shader "..." F_X 1 g_flY "0.5" Attributes { ... } }</c>.
/// The values of the material's block are kept in order; the blocks inside it (Attributes, DynamicParams and anything
/// else) are kept as they were read and written back unchanged.
/// </summary>
internal sealed class MaterialDocument
{
	public sealed class Block
	{
		public string Name;
		public List<(string Key, string Value)> Values = [];
		public List<Block> Blocks = [];

		public Block Clone() => new() { Name = Name, Values = [.. Values], Blocks = [.. Blocks.Select( x => x.Clone() )] };
	}

	public const string DefaultShader = "shaders/standard.shader";

	Block _root = new() { Name = "Layer0" };

	/// <summary>The values of the material's block, in order.</summary>
	public IReadOnlyList<(string Key, string Value)> Values => _root.Values;

	/// <summary>The blocks inside the material's block.</summary>
	public IReadOnlyList<Block> Blocks => _root.Blocks;

	public string Shader
	{
		get => Get( "shader" ) ?? DefaultShader;
		set => Set( "shader", value );
	}

	public string Get( string key )
	{
		foreach ( var (k, v) in _root.Values )
			if ( k.Equals( key, StringComparison.OrdinalIgnoreCase ) ) return v;

		return null;
	}

	public bool Has( string key ) => Get( key ) is not null;

	/// <summary>Set a value, or remove it with null. Whether anything changed.</summary>
	public bool Set( string key, string value )
	{
		var index = _root.Values.FindIndex( x => x.Key.Equals( key, StringComparison.OrdinalIgnoreCase ) );

		if ( value is null )
		{
			if ( index < 0 ) return false;
			_root.Values.RemoveAll( x => x.Key.Equals( key, StringComparison.OrdinalIgnoreCase ) );
			return true;
		}

		if ( index < 0 )
		{
			_root.Values.Add( (key, value) );
			return true;
		}

		if ( _root.Values[index].Value == value ) return false;
		_root.Values[index] = (_root.Values[index].Key, value);
		return true;
	}

	/// <summary>The feature values the material sets (<c>F_*</c> whole numbers).</summary>
	public Dictionary<string, int> Features
	{
		get
		{
			var features = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
			foreach ( var (key, value) in _root.Values )
			{
				if ( key.StartsWith( "F_", StringComparison.OrdinalIgnoreCase ) && int.TryParse( value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number ) )
					features[key] = number;
			}

			return features;
		}
	}

	public MaterialDocument Clone() => new() { _root = _root.Clone() };

	public static MaterialDocument Parse( string text )
	{
		var tokens = Tokens( text ?? "" ).ToList();
		var at = 0;
		var document = new MaterialDocument();

		// The material's block: named (Layer0), or bare
		if ( tokens.Count > 1 && tokens[0].Text != "{" && tokens[1] is { Quoted: false, Text: "{" } )
		{
			document._root.Name = tokens[0].Text;
			at = 2;
		}
		else if ( tokens.Count > 0 && tokens[0] is { Quoted: false, Text: "{" } )
		{
			at = 1;
		}

		ReadBlock( tokens, ref at, document._root );
		return document;
	}

	static void ReadBlock( List<(string Text, bool Quoted)> tokens, ref int at, Block block )
	{
		while ( at < tokens.Count )
		{
			var key = tokens[at++];
			if ( key is { Quoted: false, Text: "}" } ) return;
			if ( at >= tokens.Count ) return;

			if ( tokens[at] is { Quoted: false, Text: "{" } )
			{
				at++;
				var child = new Block { Name = key.Text };
				ReadBlock( tokens, ref at, child );
				block.Blocks.Add( child );
				continue;
			}

			block.Values.Add( (key.Text, tokens[at++].Text) );
		}
	}

	/// <summary>KeyValues tokens: quoted text, bare words and braces, with <c>//</c> comments skipped.</summary>
	static IEnumerable<(string Text, bool Quoted)> Tokens( string text )
	{
		var i = 0;
		while ( i < text.Length )
		{
			var c = text[i];
			if ( char.IsWhiteSpace( c ) ) { i++; continue; }

			if ( c == '/' && i + 1 < text.Length && text[i + 1] == '/' )
			{
				while ( i < text.Length && text[i] != '\n' ) i++;
				continue;
			}

			if ( c is '{' or '}' )
			{
				yield return (c.ToString(), false);
				i++;
				continue;
			}

			if ( c == '"' )
			{
				var end = text.IndexOf( '"', i + 1 );
				if ( end < 0 ) end = text.Length;
				yield return (text[(i + 1)..end], true);
				i = end + 1;
				continue;
			}

			var start = i;
			while ( i < text.Length && !char.IsWhiteSpace( text[i] ) && text[i] is not ('{' or '}' or '"') ) i++;
			yield return (text[start..i], false);
		}
	}

	/// <summary>
	/// The material's text, laid out as the material editor always has: the shader, its features, then the values under
	/// a comment naming each group. Without a description (a shader that can't be read) the values are written in the order
	/// they're held.
	/// </summary>
	public string ToText( MaterialShaderDescription description )
	{
		var text = new StringBuilder();
		text.Append( "// THIS FILE IS AUTO-GENERATED\n\n" );
		text.Append( _root.Name ).Append( "\n{\n" );
		text.Append( "\tshader \"" ).Append( Shader ).Append( "\"\n" );

		var written = new HashSet<string>( StringComparer.OrdinalIgnoreCase ) { "shader" };

		void Group( string name, IEnumerable<(string Key, string Value, bool Bare)> values )
		{
			var first = true;
			foreach ( var (key, value, bare) in values )
			{
				if ( !written.Add( key ) ) continue;

				if ( first )
				{
					text.Append( '\n' );
					if ( !string.IsNullOrWhiteSpace( name ) ) text.Append( "\t//---- " ).Append( name ).Append( " ----\n" );
					first = false;
				}

				text.Append( '\t' ).Append( key ).Append( ' ' );
				if ( bare ) text.Append( value );
				else text.Append( '"' ).Append( value ).Append( '"' );
				text.Append( '\n' );
			}
		}

		if ( description is { Error: null } )
		{
			foreach ( var group in description.Features.GroupBy( x => x.Group ?? "" ).OrderBy( x => x.Key, StringComparer.OrdinalIgnoreCase ) )
				Group( group.Key, group.Where( x => Get( x.Name ) is { } value && value != "0" ).Select( x => (x.Name, Get( x.Name ), true) ) );

			foreach ( var group in description.Variables.GroupBy( x => x.Group ?? "" ).OrderBy( x => x.Key, StringComparer.OrdinalIgnoreCase ) )
				Group( group.Key, group.Where( x => Has( x.Name ) ).OrderBy( x => x.Name, StringComparer.Ordinal ).Select( x => (x.Name, Get( x.Name ), false) ) );
		}

		// What the shader doesn't describe in this feature state is kept: features, then the rest
		Group( null, _root.Values.Where( x => !written.Contains( x.Key ) && IsFeature( x.Key ) && x.Value != "0" ).Select( x => (x.Key, x.Value, true) ).ToList() );
		Group( null, _root.Values.Where( x => !written.Contains( x.Key ) && !IsFeature( x.Key ) ).Select( x => (x.Key, x.Value, false) ).ToList() );

		foreach ( var block in _root.Blocks )
		{
			text.Append( '\n' );
			WriteBlock( text, block, 1 );
		}

		text.Append( '}' );
		return text.ToString();
	}

	static bool IsFeature( string key ) => key.StartsWith( "F_", StringComparison.OrdinalIgnoreCase );

	static void WriteBlock( StringBuilder text, Block block, int depth )
	{
		var indent = new string( '\t', depth );
		text.Append( indent ).Append( block.Name ).Append( '\n' ).Append( indent ).Append( "{\n" );

		foreach ( var (key, value) in block.Values )
			text.Append( indent ).Append( '\t' ).Append( key ).Append( " \"" ).Append( value ).Append( "\"\n" );

		foreach ( var child in block.Blocks )
			WriteBlock( text, child, depth + 1 );

		text.Append( indent ).Append( "}\n" );
	}

	//
	// Values, as the material editor has always written them
	//

	public static string Format( float value ) => value.ToString( "0.000", CultureInfo.InvariantCulture );

	public static string Format( int value ) => value.ToString( CultureInfo.InvariantCulture );

	public static string Format( bool value ) => value ? "1" : "0";

	/// <summary>A vector's first <paramref name="components"/> components: <c>[1.000 1.000]</c>.</summary>
	public static string Format( Vector4 value, int components )
	{
		components = components.Clamp( 1, 4 );
		return $"[{string.Join( ' ', Enumerable.Range( 0, components ).Select( i => Format( value[i] ) ) )}]";
	}

	/// <summary>A colour, always four numbers: <c>[1.000000 1.000000 1.000000 0.000000]</c>.</summary>
	public static string FormatColor( Color color, bool alpha )
	{
		static string Number( float value ) => value.ToString( "0.000000", CultureInfo.InvariantCulture );
		return $"[{Number( color.r )} {Number( color.g )} {Number( color.b )} {Number( alpha ? color.a : 0 )}]";
	}

	public static bool IsVector( string value ) => value is { Length: > 0 } && value[0] == '[';

	public static bool TryParseFloat( string value, out float number ) =>
		float.TryParse( value, NumberStyles.Float, CultureInfo.InvariantCulture, out number );

	/// <summary><c>[x y z w]</c>, missing components zero. A lone number fills x.</summary>
	public static Vector4 ParseVector( string value )
	{
		var result = new Vector4();
		if ( string.IsNullOrWhiteSpace( value ) ) return result;

		var parts = value.Trim( '[', ']', ' ' ).Split( [' ', '\t', ','], StringSplitOptions.RemoveEmptyEntries );
		for ( var i = 0; i < Math.Min( 4, parts.Length ); i++ )
			result[i] = TryParseFloat( parts[i], out var number ) ? number : 0;

		return result;
	}
}
