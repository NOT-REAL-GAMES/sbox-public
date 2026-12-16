using System;
using System.Collections.Generic;
using System.Numerics;

namespace Sandbox.ModelDoc.Source.Blend;

using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

/// <summary>
/// What a Blender file holds that a model is made of, in Blender's own space: metres (times <see cref="UnitScale"/>),
/// Z up, a character facing -Y. Matrices are row-vector (System.Numerics), translation in the fourth row.
/// </summary>
internal sealed class BlendScene
{
	public int BlenderVersion;
	public float FrameRate = 24;

	/// <summary>Metres per Blender unit (Scene Properties > Units > Unit Scale).</summary>
	public float UnitScale = 1;

	public List<BlendMesh> Meshes { get; } = new();

	/// <summary>Every armature's bones, parents before their children.</summary>
	public List<BlendBone> Bones { get; } = new();

	public List<BlendMaterial> Materials { get; } = new();
	public List<BlendAction> Actions { get; } = new();

	/// <summary>Things in the file the reader couldn't carry over, worded for the person importing it.</summary>
	public List<string> Warnings { get; } = new();
}

internal sealed class BlendMesh
{
	/// <summary>The object's name.</summary>
	public string Name;

	/// <summary>World space rest positions.</summary>
	public Vector3[] Positions = [];

	/// <summary>The vertex each face corner uses.</summary>
	public int[] CornerVertices = [];

	/// <summary>Where each face's corners start in <see cref="CornerVertices"/>; one longer than the face count.</summary>
	public int[] FaceOffsets = [0];

	/// <summary>Index into <see cref="BlendScene.Materials"/> per face, -1 for none.</summary>
	public int[] FaceMaterials = [];

	/// <summary>World space, one per face corner.</summary>
	public Vector3[] CornerNormals = [];

	/// <summary>UV maps, the one that renders first. Blender's V runs up.</summary>
	public List<(string Name, Vector2[] Corners)> UvLayers { get; } = new();

	/// <summary>Linear RGBA per face corner, or null.</summary>
	public Vector4[] CornerColors;

	/// <summary>Per vertex, up to <see cref="MaxInfluences"/> (bone, weight) pairs that add up to one; null when the mesh isn't skinned.</summary>
	public (int Bone, float Weight)[][] Weights;

	public const int MaxInfluences = 4;

	public List<BlendShapeKey> ShapeKeys { get; } = new();

	public int FaceCount => FaceOffsets.Length - 1;
}

internal sealed class BlendShapeKey
{
	public string Name;

	/// <summary>World space offset per vertex from the mesh's rest positions.</summary>
	public Vector3[] Deltas;
}

internal sealed class BlendBone
{
	public string Name;
	public int Parent = -1;

	/// <summary>Rest pose in world space. Blender bones point along their Y axis.</summary>
	public Matrix4x4 World;

	// What a pose needs
	internal string Armature;
	internal string SourceName; // as the armature names it, before names were made unique
	internal Matrix4x4 ArmatureWorld;
	internal Matrix4x4 Rest; // armature space
	internal int RotationMode;
	internal int InheritFlags;
	internal int InheritScaleMode;
	internal Vector3 PoseLocation;
	internal Vector3 PoseScale = Vector3.One;
	internal Vector3 PoseEuler;
	internal Quaternion PoseQuaternion = Quaternion.Identity;
	internal Vector3 PoseAxis = Vector3.UnitY;
	internal float PoseAngle;
}

internal sealed class BlendAction
{
	public string Name;
	public float FrameRate;

	/// <summary>Bones the action moves, as indices into <see cref="BlendScene.Bones"/>.</summary>
	public int[] Bones = [];

	/// <summary>Per frame, each bone's pose in world space, in <see cref="BlendScene.Bones"/> order.</summary>
	public Matrix4x4[][] Frames = [];
}

internal enum BlendAlphaMode
{
	Opaque,
	Clip,
	Blend
}

/// <summary>An image a material samples, and which of its channels: -1 for the colour, 0 to 3 for R, G, B, A.</summary>
internal sealed class BlendTexture
{
	/// <summary>Absolute path of the image file; null for one packed in the Blender file.</summary>
	public string Path;

	/// <summary>The image's name in Blender.</summary>
	public string Name;

	/// <summary>The file itself, for an image packed in the Blender file.</summary>
	public byte[] Packed;

	public int Channel = -1;
	public bool Invert;
}

/// <summary>A material as its Principled BSDF describes it.</summary>
internal sealed class BlendMaterial
{
	public string Name;

	public Vector4 BaseColor = new( 0.8f, 0.8f, 0.8f, 1 );
	public float Metallic;
	public float Roughness = 0.5f;
	public float Specular = 0.5f;
	public Vector3 Emission;
	public float EmissionStrength;
	public float Alpha = 1;
	public float NormalStrength = 1;

	/// <summary>How much of the surface scatters light beneath it, 0 to 1.</summary>
	public float Subsurface;

	public BlendTexture ColorTexture;
	public BlendTexture MetallicTexture;
	public BlendTexture RoughnessTexture;
	public BlendTexture SpecularTexture;
	public BlendTexture NormalTexture;
	public BlendTexture EmissionTexture;
	public BlendTexture AlphaTexture;
	public BlendTexture OcclusionTexture;

	public BlendAlphaMode AlphaMode;
	public float AlphaThreshold = 0.5f;
	public bool TwoSided;
}
