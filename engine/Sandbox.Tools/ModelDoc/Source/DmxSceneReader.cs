using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;

namespace Sandbox.ModelDoc.Source;

using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

internal sealed class DmxElement
{
	public string Type = "";
	public string Name = "";
	public readonly Dictionary<string, object> Attributes = new( StringComparer.Ordinal );

	public object this[string name] => Attributes.TryGetValue( name, out var value ) ? value : null;
	public DmxElement Element( string name ) => this[name] as DmxElement;
	public IEnumerable<DmxElement> Elements( string name ) => (this[name] as List<object>)?.OfType<DmxElement>() ?? [];
	public List<object> Array( string name ) => this[name] as List<object> ?? [];
}

/// <summary>Valve's DMX model files, binary (versions 2 to 9) or keyvalues2 text.</summary>
internal static class DmxSceneReader
{
	/// <summary>Seconds; the binary encoding keeps time in ten-thousandths of a second.</summary>
	internal readonly record struct DmxTime( double Seconds );

	public static SourceScene Read( byte[] data ) => BuildScene( ReadElements( data )[0] );

	/// <summary>Every element of the file; the first is its root.</summary>
	internal static List<DmxElement> ReadElements( byte[] data )
	{
		var headerEnd = System.Array.IndexOf( data, (byte)'\n' );
		if ( headerEnd < 0 )
			throw new InvalidDataException( "Not a DMX file." );

		var header = Encoding.ASCII.GetString( data, 0, headerEnd );
		if ( !header.StartsWith( "<!-- dmx encoding ", StringComparison.Ordinal ) )
			throw new InvalidDataException( "Not a DMX file." );

		var words = header.Split( ' ', StringSplitOptions.RemoveEmptyEntries );
		var encoding = words.Length > 3 ? words[3] : "";
		var version = words.Length > 4 && int.TryParse( words[4], out var v ) ? v : 0;

		var elements = encoding == "binary"
			? ReadBinary( data, version )
			: encoding.StartsWith( "keyvalues2", StringComparison.Ordinal )
				? new Kv2Parser( Encoding.UTF8.GetString( data, headerEnd + 1, data.Length - headerEnd - 1 ) ).Parse()
				: throw new InvalidDataException( $"DMX encoding '{encoding}' can't be read." );

		if ( elements.Count == 0 )
			throw new InvalidDataException( "The DMX file holds no elements." );

		return elements;
	}

	// ------------------------------------------------------------------ binary

	private static List<DmxElement> ReadBinary( byte[] data, int version )
	{
		using var stream = new MemoryStream( data );
		using var reader = new BinaryReader( stream, Encoding.UTF8 );
		while ( reader.ReadByte() != 0 ) { } // header, through its terminator

		// Versions from 6 on start with prefix attribute elements
		if ( version >= 6 )
		{
			var prefixCount = reader.ReadInt32();
			for ( var index = 0; index < prefixCount; index++ )
			{
				var count = reader.ReadInt32();
				for ( var attribute = 0; attribute < count; attribute++ )
				{
					ReadCString( reader ); // the prefix's attribute names aren't in the string table
					SkipPrefixValue( reader );
				}
			}
		}

		var strings = new List<string>();
		if ( version >= 2 )
		{
			var count = version >= 4 ? reader.ReadInt32() : reader.ReadInt16();
			for ( var index = 0; index < count; index++ )
				strings.Add( ReadCString( reader ) );
		}

		string Str() => StringAt( strings, version >= 5 ? reader.ReadInt32() : reader.ReadInt16() );

		var elementCount = reader.ReadInt32();
		var elements = new List<DmxElement>( elementCount );
		for ( var index = 0; index < elementCount; index++ )
		{
			var element = new DmxElement { Type = version >= 2 ? Str() : ReadCString( reader ) };
			if ( version == 7 || version == 8 )
				reader.ReadInt32(); // per-element file id, unused here

			element.Name = version >= 4 ? Str() : ReadCString( reader );
			reader.ReadBytes( 16 ); // GUID
			elements.Add( element );
		}

		var arrayOffset = version >= 9 ? 32 : 14;
		foreach ( var element in elements )
		{
			var count = reader.ReadInt32();
			for ( var index = 0; index < count; index++ )
			{
				var name = version >= 2 ? Str() : ReadCString( reader );
				var type = reader.ReadByte();
				object value;
				if ( type > arrayOffset )
				{
					var length = reader.ReadInt32();
					var list = new List<object>( Math.Min( length, 1 << 20 ) );
					for ( var item = 0; item < length; item++ )
						list.Add( ReadBinaryValue( reader, type - arrayOffset, elements, inArray: true, Str, version ) );

					value = list;
				}
				else
				{
					value = ReadBinaryValue( reader, type, elements, inArray: false, Str, version );
				}

				element.Attributes[name] = value;
			}
		}

		return elements;
	}

	private static void SkipPrefixValue( BinaryReader reader )
	{
		// Prefix values are self-describing scalars: a type byte, then the value
		var type = reader.ReadByte();
		switch ( type )
		{
			case 2: case 3: case 7: reader.ReadInt32(); break;
			case 4: case 16: reader.ReadByte(); break;
			case 5: ReadCString( reader ); break;
			case 15: reader.ReadInt64(); break;
			default: throw new InvalidDataException( $"Unsupported DMX prefix attribute type {type}." );
		}
	}

	private static object ReadBinaryValue( BinaryReader reader, int type, List<DmxElement> elements, bool inArray, Func<string> str, int version )
	{
		switch ( type )
		{
			case 1:
			{
				var index = reader.ReadInt32();
				if ( index == -2 )
				{
					ReadCString( reader ); // an element in another file, by GUID
					return null;
				}

				return index >= 0 && index < elements.Count ? elements[index] : null;
			}
			case 2: return reader.ReadInt32();
			case 3: return reader.ReadSingle();
			case 4: return reader.ReadByte() != 0;
			case 5: return inArray || version < 4 ? ReadCString( reader ) : str();
			case 6: return reader.ReadBytes( reader.ReadInt32() );
			case 7: return new DmxTime( reader.ReadInt32() / 10000.0 );
			case 8: return reader.ReadBytes( 4 );
			case 9: return new Vector2( reader.ReadSingle(), reader.ReadSingle() );
			case 10: return new Vector3( reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle() );
			case 11: return new Vector4( reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle() );
			case 12: return new Vector3( reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle() );
			case 13: return new Quaternion( reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle() );
			case 14:
			{
				var m = new float[16];
				for ( var i = 0; i < 16; i++ ) m[i] = reader.ReadSingle();
				return m;
			}
			case 15: return reader.ReadUInt64();
			case 16: return reader.ReadByte();
			default: throw new InvalidDataException( $"Unsupported DMX attribute type {type}." );
		}
	}

	private static string StringAt( List<string> strings, int index ) => index >= 0 && index < strings.Count ? strings[index] : "";

	private static string ReadCString( BinaryReader reader )
	{
		var bytes = new List<byte>();
		byte b;
		while ( (b = reader.ReadByte()) != 0 )
			bytes.Add( b );

		return Encoding.UTF8.GetString( bytes.ToArray() );
	}

	// ------------------------------------------------------------------ keyvalues2

	private sealed class Kv2Parser
	{
		private readonly string _text;
		private int _position;
		private readonly Dictionary<string, DmxElement> _byId = new( StringComparer.OrdinalIgnoreCase );
		private readonly List<(DmxElement Owner, string Attribute, int Index, string Id)> _references = new();

		public Kv2Parser( string text ) => _text = text;

		public List<DmxElement> Parse()
		{
			var roots = new List<DmxElement>();
			while ( Peek() is { } token )
			{
				if ( token == "," ) { Next(); continue; }
				var type = Next();
				roots.Add( ReadElementBody( type ) );
			}

			foreach ( var (owner, attribute, index, id) in _references )
			{
				_byId.TryGetValue( id, out var target );
				if ( index < 0 )
					owner.Attributes[attribute] = target;
				else if ( owner.Attributes[attribute] is List<object> list )
					list[index] = target;
			}

			return roots;
		}

		private DmxElement ReadElementBody( string type )
		{
			Expect( "{" );
			var element = new DmxElement { Type = type };

			while ( Peek() is { } token && token != "}" )
			{
				var name = Next();
				var valueType = Next();

				if ( valueType == "{" )
				{
					// Inline element whose type is the attribute's second word: handled by Next() returning "{" means bad input
					throw new InvalidDataException( $"Unexpected '{{' after '{name}' in DMX." );
				}

				if ( Peek() == "{" )
				{
					element.Attributes[name] = ReadElementBody( valueType );
					continue;
				}

				if ( valueType.EndsWith( "_array", StringComparison.Ordinal ) )
				{
					element.Attributes[name] = ReadArray( element, name, valueType[..^6] );
					continue;
				}

				var text = Next();
				switch ( valueType )
				{
					case "elementid":
						if ( name == "id" ) _byId[text] = element;
						break;
					case "element":
						element.Attributes[name] = null;
						if ( text.Length > 0 ) _references.Add( (element, name, -1, text) );
						break;
					default:
						if ( name == "name" && valueType == "string" ) element.Name = text;
						element.Attributes[name] = ParseScalar( valueType, text );
						break;
				}
			}

			Expect( "}" );
			return element;
		}

		private List<object> ReadArray( DmxElement owner, string attribute, string type )
		{
			Expect( "[" );
			var list = new List<object>();
			while ( Peek() is { } token && token != "]" )
			{
				if ( token == "," ) { Next(); continue; }

				var item = Next();
				if ( type == "element" )
				{
					if ( Peek() == "{" )
					{
						list.Add( ReadElementBody( item ) );
					}
					else if ( item == "element" )
					{
						// A reference: "element" "guid"
						_references.Add( (owner, attribute, list.Count, Next()) );
						list.Add( null );
					}
					else
					{
						list.Add( null );
					}

					continue;
				}

				list.Add( ParseScalar( type, item ) );
			}

			Expect( "]" );
			return list;
		}

		private static object ParseScalar( string type, string text )
		{
			float F( string s ) => float.TryParse( s, NumberStyles.Float, CultureInfo.InvariantCulture, out var f ) ? f : 0;
			float[] Floats() => text.Split( ' ', StringSplitOptions.RemoveEmptyEntries ).Select( F ).ToArray();

			switch ( type )
			{
				case "int": return int.TryParse( text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i ) ? i : 0;
				case "float": return F( text );
				case "bool": return text == "1" || text.Equals( "true", StringComparison.OrdinalIgnoreCase );
				case "time": return new DmxTime( F( text ) );
				case "vector2": { var f = Floats(); return f.Length >= 2 ? new Vector2( f[0], f[1] ) : Vector2.Zero; }
				case "vector3":
				case "qangle": { var f = Floats(); return f.Length >= 3 ? new Vector3( f[0], f[1], f[2] ) : Vector3.Zero; }
				case "vector4": { var f = Floats(); return f.Length >= 4 ? new Vector4( f[0], f[1], f[2], f[3] ) : Vector4.Zero; }
				case "quaternion": { var f = Floats(); return f.Length >= 4 ? new Quaternion( f[0], f[1], f[2], f[3] ) : Quaternion.Identity; }
				default: return text;
			}
		}

		private void Expect( string token )
		{
			var found = Next();
			if ( found != token )
				throw new InvalidDataException( $"Expected '{token}' in DMX, found '{found}'." );
		}

		private string _peeked;

		private string Peek() => _peeked ??= Read();

		private string Next()
		{
			var token = Peek();
			_peeked = null;
			return token ?? throw new InvalidDataException( "Unexpected end of DMX." );
		}

		private string Read()
		{
			while ( _position < _text.Length )
			{
				var c = _text[_position];
				if ( char.IsWhiteSpace( c ) ) { _position++; continue; }
				if ( c == '/' && _position + 1 < _text.Length && _text[_position + 1] == '/' )
				{
					while ( _position < _text.Length && _text[_position] != '\n' ) _position++;
					continue;
				}

				break;
			}

			if ( _position >= _text.Length )
				return null;

			var ch = _text[_position];
			if ( ch is '{' or '}' or '[' or ']' or ',' )
			{
				_position++;
				return ch.ToString();
			}

			if ( ch == '"' )
			{
				var builder = new StringBuilder();
				_position++;
				while ( _position < _text.Length && _text[_position] != '"' )
				{
					if ( _text[_position] == '\\' && _position + 1 < _text.Length )
						_position++;

					builder.Append( _text[_position++] );
				}

				_position++;
				return builder.ToString();
			}

			var start = _position;
			while ( _position < _text.Length && !char.IsWhiteSpace( _text[_position] ) && _text[_position] is not ('{' or '}' or '[' or ']' or ',') )
				_position++;

			return _text[start.._position];
		}
	}

	// ------------------------------------------------------------------ scene

	private static SourceScene BuildScene( DmxElement root )
	{
		var scene = new SourceScene();
		var model = root.Element( "model" ) ?? root.Element( "skeleton" );
		var axes = AxisConversion( model?.Element( "axisSystem" ) ?? root.Element( "skeleton" )?.Element( "axisSystem" ) );

		if ( model is not null )
		{
			var joints = new HashSet<DmxElement>( model.Elements( "jointList" ) );
			var visited = new HashSet<DmxElement>();
			var morphs = new HashSet<string>( StringComparer.Ordinal );

			void Visit( DmxElement dag, Matrix4x4 parentWorld, string parentBone )
			{
				if ( dag is null || !visited.Add( dag ) )
					return;

				var local = Local( dag.Element( "transform" ) );
				var world = local * parentWorld;
				var boneParent = parentBone;

				var isBone = dag.Type == "DmeJoint" || joints.Contains( dag );
				if ( isBone )
				{
					Matrix4x4.Decompose( local, out _, out var rotation, out var position );
					if ( parentBone is null )
					{
						// Root bones carry the axis change
						Matrix4x4.Decompose( local * axes, out _, out rotation, out position );
					}

					scene.Bones.Add( new SourceSceneBone( dag.Name, parentBone ?? "", position, Quaternion.Normalize( rotation ) ) );
					boneParent = dag.Name;
				}

				if ( dag.Element( "shape" ) is { Type: "DmeMesh" } mesh )
					AddMesh( scene, dag.Name, mesh, world * axes, morphs );

				foreach ( var child in dag.Elements( "children" ) )
					Visit( child, world, boneParent );
			}

			foreach ( var child in model.Elements( "children" ) )
				Visit( child, Matrix4x4.Identity, null );

			// Joints that hang off the joint list without being children of the model
			foreach ( var joint in joints.Where( x => !visited.Contains( x ) ) )
				Visit( joint, Matrix4x4.Identity, null );
		}

		ReadTakes( scene, root );
		return scene;
	}

	private static Matrix4x4 Local( DmxElement transform )
	{
		if ( transform is null )
			return Matrix4x4.Identity;

		var position = transform["position"] is Vector3 p ? p : Vector3.Zero;
		var orientation = transform["orientation"] is Quaternion q ? q : Quaternion.Identity;
		var scale = transform["scale"] is float s ? s : 1f;
		return Matrix4x4.CreateScale( scale ) * Matrix4x4.CreateFromQuaternion( orientation ) * Matrix4x4.CreateTranslation( position );
	}

	// DmeAxisSystem: upAxis 1 = X, 2 = Y, 3 = Z (negative flips). Files written Y up turn Z up the way FBX ones do.
	private static Matrix4x4 AxisConversion( DmxElement axisSystem )
	{
		var up = axisSystem?["upAxis"] switch { int i => i, string s when s.Equals( "Y", StringComparison.OrdinalIgnoreCase ) => 2, _ => 3 };
		if ( Math.Abs( up ) != 2 )
			return Matrix4x4.Identity;

		// file (x, y, z) -> engine (z, x, y)
		return new Matrix4x4(
			0, 1, 0, 0,
			0, 0, 1, 0,
			1, 0, 0, 0,
			0, 0, 0, 1 );
	}

	private static void AddMesh( SourceScene scene, string name, DmxElement mesh, Matrix4x4 transform, HashSet<string> morphs )
	{
		var state = mesh.Element( "currentState" ) ?? mesh.Element( "bindState" ) ?? mesh.Elements( "baseStates" ).FirstOrDefault();
		if ( state is null )
			return;

		var positions = state.Array( "position$0" ).Concat( state.Array( "positions" ) ).OfType<Vector3>().ToArray();
		var positionIndices = state.Array( "position$0Indices" ).Concat( state.Array( "positionsIndices" ) ).OfType<int>().ToArray();

		var converted = positions.Select( x => Vector3.Transform( x, transform ) ).ToArray();
		var indices = new List<uint>();
		var polygon = new List<uint>( 8 );

		foreach ( var faceSet in mesh.Elements( "faceSets" ) )
		{
			if ( faceSet.Element( "material" ) is { } material )
				scene.AddMaterial( material["mtlName"] as string is { Length: > 0 } mtlName ? mtlName : material.Name );

			foreach ( var face in faceSet.Array( "faces" ).OfType<int>() )
			{
				if ( face < 0 )
				{
					SourceSceneReader.AddPolygon( indices, polygon );
					polygon.Clear();
					continue;
				}

				var position = face < positionIndices.Length ? positionIndices[face] : face;
				if ( position >= 0 && position < converted.Length )
					polygon.Add( (uint)position );
			}

			SourceSceneReader.AddPolygon( indices, polygon );
			polygon.Clear();
		}

		var result = new SourceSceneMesh { Name = string.IsNullOrEmpty( name ) ? mesh.Name : name, Positions = converted, Indices = indices.ToArray() };
		result.Streams.AddRange( state.Array( "vertexFormat" ).OfType<string>() );
		if ( result.Streams.Count == 0 )
			result.Streams.Add( "position$0" );

		scene.Meshes.Add( result );

		foreach ( var delta in mesh.Elements( "deltaStates" ) )
		{
			if ( !string.IsNullOrEmpty( delta.Name ) && morphs.Add( delta.Name ) )
				scene.MorphChannels.Add( delta.Name );
		}
	}

	private static void ReadTakes( SourceScene scene, DmxElement root )
	{
		var list = root.Element( "animationList" );
		if ( list is null )
			return;

		var listRate = list["frameRate"] switch { int i => i, float f => f, _ => 30f };
		foreach ( var clip in list.Elements( "animations" ) )
		{
			var rate = clip["frameRate"] switch { int i => (float)i, float f => f, _ => (float)listRate };
			if ( rate <= 0 ) rate = 30;

			var timeFrame = clip.Element( "timeFrame" );
			var duration = (timeFrame?["duration"] ?? timeFrame?["durationTime"]) is DmxTime time ? time.Seconds : 0;
			scene.Takes.Add( new SourceSceneTake( clip.Name, (int)Math.Round( duration * rate ) + 1, rate ) );
		}
	}
}
