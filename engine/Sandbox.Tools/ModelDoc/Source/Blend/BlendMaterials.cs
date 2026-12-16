using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;

namespace Sandbox.ModelDoc.Source.Blend;

using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

internal sealed partial class BlendSceneReader
{
	private readonly Dictionary<int, int> _materialIndices = new();

	private int MaterialIndex( BlendRef material )
	{
		if ( _materialIndices.TryGetValue( material.Offset, out var index ) )
			return index;

		index = _scene.Materials.Count;
		_materialIndices[material.Offset] = index;

		var result = new BlendMaterial { Name = material.IdName };
		_scene.Materials.Add( result );

		try
		{
			ReadMaterial( material, result );
		}
		catch ( Exception e ) when ( e is InvalidDataException or IndexOutOfRangeException or ArgumentException )
		{
			_scene.Warnings.Add( $"Material '{result.Name}' couldn't be read fully: {e.Message}" );
		}

		return index;
	}

	private sealed class Node
	{
		public BlendRef Ref;
		public string Type;
		public Dictionary<string, BlendRef> Inputs = new( StringComparer.Ordinal );
		public List<BlendRef> InputOrder = new();
	}

	/// <summary>A material's nodes, and for each input socket the node and output socket that feed it.</summary>
	private sealed class Graph
	{
		public Dictionary<int, Node> Nodes = new();
		public Dictionary<int, (Node Node, BlendRef Socket)> Sources = new();
	}

	private void ReadMaterial( BlendRef material, BlendMaterial result )
	{
		// What the material is without nodes: the viewport colour and its sliders
		result.BaseColor = new Vector4( material.Float( "r", 0.8f ), material.Float( "g", 0.8f ), material.Float( "b", 0.8f ), material.Float( "a", 1 ) );
		result.Metallic = material.Float( "metallic" );
		result.Roughness = material.Float( "roughness", 0.5f );
		result.AlphaThreshold = material.Float( "alpha_threshold", 0.5f );

		var tree = material.Ref( "nodetree" );
		if ( tree.IsNull || (material.Has( "use_nodes" ) && material.Int( "use_nodes" ) == 0 && _file.Version < 500) )
			return;

		var graph = new Graph();
		foreach ( var node in tree.List( "nodes" ) )
		{
			var entry = new Node { Ref = node, Type = node.String( "idname" ) };
			foreach ( var socket in node.List( "inputs" ) )
			{
				entry.Inputs.TryAdd( socket.String( "identifier" ), socket );
				entry.Inputs.TryAdd( socket.String( "name" ), socket );
				entry.InputOrder.Add( socket );
			}

			graph.Nodes[node.Offset] = entry;
		}

		foreach ( var link in tree.List( "links" ) )
		{
			var from = link.Target( "fromnode" );
			var to = link.Target( "tosock" );
			var socket = link.Ref( "fromsock" );
			if ( from is null || to is null || socket.IsNull || !graph.Nodes.TryGetValue( from.Offset, out var node ) )
				continue;

			// Muted links carry nothing
			if ( (link.Int( "flag" ) & (1 << 4)) != 0 )
				continue;

			graph.Sources[to.Offset] = (node, socket);
		}

		// The shader the output's surface comes from, a Principled BSDF if any is on the way
		var output = graph.Nodes.Values.Where( x => x.Type == "ShaderNodeOutputMaterial" )
			.OrderByDescending( x => (x.Ref.Int( "flag" ) & (1 << 5)) != 0 ) // the active output
			.FirstOrDefault();

		Node shader = null;
		if ( output is not null && output.Inputs.TryGetValue( "Surface", out var surface ) )
			shader = FindShader( graph, surface, 0 );

		shader ??= graph.Nodes.Values.FirstOrDefault( x => x.Type == "ShaderNodeBsdfPrincipled" );
		if ( shader is null )
			return;

		BlendRef Input( params string[] names )
		{
			foreach ( var name in names )
			{
				if ( shader.Inputs.TryGetValue( name, out var socket ) )
					return socket;
			}

			return default;
		}

		var color = Input( "Base Color", "Color" );
		if ( color.IsValid )
		{
			var value = SocketColor( color );
			result.BaseColor = new Vector4( value.X, value.Y, value.Z, 1 );
			result.ColorTexture = Trace( graph, color, 0 );
			if ( result.ColorTexture is not null )
				result.BaseColor = Vector4.One;
		}

		if ( shader.Type == "ShaderNodeEmission" )
		{
			// An Emission shader is all glow
			result.Emission = new Vector3( result.BaseColor.X, result.BaseColor.Y, result.BaseColor.Z );
			result.EmissionTexture = result.ColorTexture;
			result.EmissionStrength = SocketFloat( Input( "Strength" ), 1 );
		}

		if ( shader.Type != "ShaderNodeBsdfPrincipled" )
			return;

		Scalar( Input( "Metallic" ), ref result.Metallic, ref result.MetallicTexture );
		Scalar( Input( "Roughness" ), ref result.Roughness, ref result.RoughnessTexture );
		Scalar( Input( "Specular IOR Level", "Specular" ), ref result.Specular, ref result.SpecularTexture );
		Scalar( Input( "Alpha" ), ref result.Alpha, ref result.AlphaTexture );
		result.Subsurface = Math.Clamp( SocketFloat( Input( "Subsurface Weight", "Subsurface" ), 0 ), 0, 1 );

		void Scalar( BlendRef socket, ref float value, ref BlendTexture texture )
		{
			if ( socket.IsNull )
				return;

			value = SocketFloat( socket, value );
			texture = Trace( graph, socket, 0 );
			if ( texture is not null )
			{
				value = 1;

				// A colour output plugged into a number is read as its brightness; a greyscale map's red does
				if ( texture.Channel < 0 )
					texture.Channel = 0;
			}
		}

		var emission = Input( "Emission Color", "Emission" );
		if ( emission.IsValid )
		{
			var value = SocketColor( emission );
			result.Emission = new Vector3( value.X, value.Y, value.Z );
			result.EmissionStrength = SocketFloat( Input( "Emission Strength" ), 1 );
			result.EmissionTexture = Trace( graph, emission, 0 );
			if ( result.EmissionTexture is not null )
				result.Emission = Vector3.One;
			else if ( result.Emission == Vector3.Zero )
				result.EmissionStrength = 0;
		}

		// Normal: an image through a Normal Map node
		var normal = Input( "Normal" );
		if ( normal.IsValid && graph.Sources.TryGetValue( normal.Offset, out var normalSource ) )
		{
			var node = normalSource.Node;
			if ( node.Type == "ShaderNodeBump" && node.Inputs.TryGetValue( "Normal", out var through ) && graph.Sources.TryGetValue( through.Offset, out var behind ) )
				node = behind.Node;

			if ( node.Type == "ShaderNodeNormalMap" && node.Inputs.TryGetValue( "Color", out var normalColor ) )
			{
				result.NormalTexture = Trace( graph, normalColor, 0 );
				if ( node.Inputs.TryGetValue( "Strength", out var strength ) )
					result.NormalStrength = SocketFloat( strength, 1 );
			}
		}

		// Alpha does something only when it's below one or comes from an image
		var cutout = result.AlphaTexture is not null || result.Alpha < 0.999f;
		if ( cutout )
		{
			// Blend Mode: 3 is Alpha Clip, 4 Alpha Hashed (dithered, nearest to a cutout), 5 Alpha Blend
			var method = material.Int( "blend_method" );
			result.AlphaMode = method is 3 or 4 ? BlendAlphaMode.Clip : BlendAlphaMode.Blend;
		}
	}

	private Node FindShader( Graph graph, BlendRef socket, int depth )
	{
		if ( depth > 8 || !graph.Sources.TryGetValue( socket.Offset, out var source ) )
			return null;

		var node = source.Node;
		if ( node.Type is "ShaderNodeBsdfPrincipled" )
			return node;

		// Mix and Add shaders: whichever side leads to a Principled BSDF
		Node fallback = node.Type is "ShaderNodeBsdfDiffuse" or "ShaderNodeEmission" or "ShaderNodeBsdfGlossy" or "ShaderNodeBsdfAnisotropic" ? node : null;
		foreach ( var input in node.InputOrder )
		{
			var found = FindShader( graph, input, depth + 1 );
			if ( found?.Type == "ShaderNodeBsdfPrincipled" )
				return found;

			fallback ??= found;
		}

		return fallback;
	}

	/// <summary>The image an input ends up reading, through the nodes that pass one on (Separate Color, Mix, Invert, curves...).</summary>
	private BlendTexture Trace( Graph graph, BlendRef socket, int depth )
	{
		if ( depth > 8 || !graph.Sources.TryGetValue( socket.Offset, out var source ) )
			return null;

		var node = source.Node;
		var output = source.Socket.String( "identifier" );
		switch ( node.Type )
		{
			case "ShaderNodeTexImage":
			{
				var texture = ReadImage( node.Ref.Ref( "id" ) );
				if ( texture is not null && output == "Alpha" )
					texture.Channel = 3;

				return texture;
			}

			case "ShaderNodeSeparateColor":
			case "ShaderNodeSeparateRGB":
			case "ShaderNodeSeparateXYZ":
			{
				var texture = node.InputOrder.Count > 0 ? Trace( graph, node.InputOrder[0], depth + 1 ) : null;
				if ( texture is not null )
					texture.Channel = output switch { "Red" or "R" or "X" => 0, "Green" or "G" or "Y" => 1, "Blue" or "B" or "Z" => 2, _ => texture.Channel };

				return texture;
			}

			case "ShaderNodeInvert":
			{
				var texture = node.Inputs.TryGetValue( "Color", out var color ) ? Trace( graph, color, depth + 1 ) : null;
				if ( texture is not null )
					texture.Invert = !texture.Invert;

				return texture;
			}

			case "ShaderNodeTexCoord":
			case "ShaderNodeUVMap":
			case "ShaderNodeMapping":
				return null;

			default:
				foreach ( var input in node.InputOrder )
				{
					// A Mix node's factor isn't one of the things mixed
					var name = input.String( "identifier" );
					if ( name is "Fac" or "Factor" or "Factor_Float" or "Factor_Vector" or "Vector" )
						continue;

					if ( Trace( graph, input, depth + 1 ) is { } texture )
						return texture;
				}

				return null;
		}
	}

	private BlendTexture ReadImage( BlendRef image )
	{
		if ( image.IsNull || image.Type.Name != "Image" )
			return null;

		var result = new BlendTexture { Name = image.IdName };

		// Packed in the Blender file
		var packed = image.List( "packedfiles" ).Select( x => x.Ref( "packedfile" ) ).FirstOrDefault( x => x.IsValid );
		if ( packed.IsNull )
			packed = image.Ref( "packedfile" );

		if ( packed.IsValid )
		{
			var bytes = packed.Bytes( "data" );
			var size = Math.Min( packed.Int( "size" ), bytes.Length );
			if ( size > 0 )
			{
				result.Packed = bytes[..size].ToArray();
				return result;
			}
		}

		// 1 is an image file; generated images, renders and movies have nothing to copy
		if ( image.Int( "source", 1 ) != 1 )
			return null;

		var path = image.String( image.FirstField( "filepath", "name" ) ?? "name" );
		if ( string.IsNullOrWhiteSpace( path ) )
			return null;

		// "//" starts a path relative to the Blender file
		path = path.Replace( '\\', '/' );
		if ( path.StartsWith( "//", StringComparison.Ordinal ) )
			path = _path is null ? path[2..] : Path.GetFullPath( Path.Combine( Path.GetDirectoryName( Path.GetFullPath( _path ) ) ?? "", path[2..] ) );

		result.Path = path;
		return result;
	}

	private Vector4 SocketColor( BlendRef socket )
	{
		var value = _file.RefTo( socket.Target( "default_value" ) );
		if ( value.IsNull )
			return new Vector4( 0.8f, 0.8f, 0.8f, 1 );

		var floats = value.Floats( "value" );
		return floats.Length >= 4 ? new Vector4( floats[0], floats[1], floats[2], floats[3] )
			: floats.Length >= 3 ? new Vector4( floats[0], floats[1], floats[2], 1 )
			: floats.Length == 1 ? new Vector4( floats[0], floats[0], floats[0], 1 )
			: new Vector4( 0.8f, 0.8f, 0.8f, 1 );
	}

	private float SocketFloat( BlendRef socket, float fallback )
	{
		if ( socket.IsNull )
			return fallback;

		var value = _file.RefTo( socket.Target( "default_value" ) );
		if ( value.IsNull )
			return fallback;

		var floats = value.Floats( "value" );
		return floats.Length > 0 ? floats[0] : fallback;
	}
}
