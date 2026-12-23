using Rhino.DocObjects;

namespace Speckle.Converters.Rhino.ToSpeckle.Meshing;

/// <summary>
/// Names the Rhino object whose geometry is being converted, so the mesh converter can send the texture coordinates
/// of that object's texture mapping. A converter only receives geometry, and a mapping belongs to the object.
/// </summary>
/// <remarks>
/// Without a current object, meshes keep the coordinates they already hold: a Brep's fresh display mesh gets its
/// surface parameters, which is right only for Rhino's default surface mapping.
/// </remarks>
public sealed class TextureMappingScope
{
  private const int DEFAULT_CHANNEL = 1;

  public RhinoObject? Current { get; private set; }

  /// <summary>Makes <paramref name="rhinoObject"/> current until the returned scope is disposed.</summary>
  public IDisposable Enter(RhinoObject rhinoObject)
  {
    RhinoObject? previous = Current;
    Current = rhinoObject;
    return new Restore(this, previous);
  }

  /// <summary>
  /// Returns a copy of <paramref name="mesh"/> carrying the current object's mapped texture coordinates, or
  /// <paramref name="mesh"/> itself when no object is current or it has no texture mapping of its own.
  /// The copy can have more vertices than <paramref name="mesh"/>.
  /// </summary>
  public RG.Mesh WithMappedTextureCoordinates(RG.Mesh mesh)
  {
    RhinoObject? rhinoObject = Current;
    if (rhinoObject is null || !rhinoObject.HasTextureMapping())
    {
      return mesh;
    }

    // One UV set per mesh: the default channel, else the lowest one the object has.
    int[] channels = rhinoObject.GetTextureChannels();
    if (channels.Length == 0)
    {
      return mesh;
    }
    int channel = Array.IndexOf(channels, DEFAULT_CHANNEL) >= 0 ? DEFAULT_CHANNEL : channels.Min();

    using var mapping = rhinoObject.GetTextureMapping(channel, out RG.Transform objectTransform);
    if (mapping is null)
    {
      return mesh;
    }

    // A copy: for a mesh object this is the document's own geometry.
    RG.Mesh mapped = mesh.DuplicateMesh();
    mapped.SetTextureCoordinates(mapping, objectTransform, false);

    if (mapped.TextureCoordinates.Count != mapped.Vertices.Count)
    {
      mapped.Dispose();
      return mesh;
    }

    // A mapping splits the vertices on its seams, and Rhino leaves n-gon boundaries on the unsplit ones.
    if (mapped.Vertices.Count != mesh.Vertices.Count)
    {
      mapped.Ngons.Clear();
    }
    return mapped;
  }

  private sealed class Restore(TextureMappingScope scope, RhinoObject? previous) : IDisposable
  {
    public void Dispose() => scope.Current = previous;
  }
}
