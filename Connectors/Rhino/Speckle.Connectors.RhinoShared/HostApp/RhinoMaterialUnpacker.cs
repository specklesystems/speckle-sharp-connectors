using System.IO;
using Microsoft.Extensions.Logging;
using Rhino;
using Rhino.DocObjects;
using Rhino.Render;
using Speckle.Objects.Other;
using Speckle.Sdk;
using Material = Rhino.DocObjects.Material;
using PhysicallyBasedMaterial = Rhino.DocObjects.PhysicallyBasedMaterial;
using RenderMaterial = Rhino.Render.RenderMaterial;
using SpeckleRenderMaterial = Speckle.Objects.Other.RenderMaterial;
using Texture = Rhino.DocObjects.Texture;

namespace Speckle.Connectors.Rhino.HostApp;

/// <summary>One image texture read off a Rhino material: the file's bytes plus how Rhino samples it.</summary>
/// <param name="Transform">Row-major 3x3 UV transform, applied to a column vector.</param>
/// <param name="MappingChannel">The Rhino mapping channel whose UVs this texture is drawn with.</param>
internal sealed record RhinoTexture(
  byte[] Content,
  string MimeType,
  double[] Transform,
  bool ClampU,
  bool ClampV,
  int MappingChannel
);

/// <summary>The image textures of one Rhino material. <paramref name="Key"/> is the key of the material's
/// <see cref="RenderMaterialProxy"/>, so the two can be matched up.</summary>
internal sealed record RhinoTexturedMaterial(
  string Key,
  string? Name,
  RhinoTexture Diffuse,
  RhinoTexture? Roughness,
  RhinoTexture? Metalness
);

public class RhinoMaterialUnpacker
{
  private readonly ILogger<RhinoMaterialUnpacker> _logger;

  /// <summary>
  /// For send operations
  /// </summary>
  private Dictionary<string, RenderMaterialProxy> RenderMaterialProxies { get; } = new();

  /// <summary>The Rhino material each proxy was built from, by proxy key.</summary>
  private Dictionary<string, (RenderMaterial? Render, Material? Plain)> Sources { get; } = new();

  private readonly Dictionary<string, byte[]?> _imageFiles = new(StringComparer.OrdinalIgnoreCase);

  public RhinoMaterialUnpacker(ILogger<RhinoMaterialUnpacker> logger)
  {
    _logger = logger;
  }

  /// <summary>
  /// Processes an object's material and adds the object id to a material proxy in <see cref="RenderMaterialProxies"/> if object color is set ByObject or ByParent.
  /// </summary>
  /// <param name="objId"></param>
  private void ProcessObjectMaterial(
    string objId,
    RenderMaterial? renderMaterial,
    Material? material,
    ObjectMaterialSource source
  )
  {
    switch (source)
    {
      case ObjectMaterialSource.MaterialFromObject:
        AddObjectIdToRenderMaterialProxy(objId, renderMaterial, material);
        break;

      // POC: skip if object material source is *not* by object. we don't support render material inheritance atm bc alex disagrees with the concept
      default:
        break;
    }
  }

  private void AddObjectIdToRenderMaterialProxy(string objectId, RenderMaterial? renderMaterial, Material? material)
  {
    // NOTE: material ids are not the same, even if the underlying material is. the number of materials in the mat table corresponds
    // with the number of objects, and each material will get a new id, even if it is THE SAME. shockingly, TY bob, material names
    // are unique so we use those for identity checks rather than the material's id.
    string? renderMaterialId = renderMaterial?.Name ?? material?.Name; //renderMaterial?.Id.ToString() ?? material?.Id.ToString();

    if (renderMaterialId is not null)
    {
      if (RenderMaterialProxies.TryGetValue(renderMaterialId, out RenderMaterialProxy? proxy))
      {
        proxy.objects.Add(objectId);
      }
      else
      {
        if (
          ConvertMaterialToRenderMaterialProxy(renderMaterialId, renderMaterial, material)
          is RenderMaterialProxy newRenderMaterial
        )
        {
          newRenderMaterial.objects.Add(objectId);
          RenderMaterialProxies[renderMaterialId] = newRenderMaterial;
          Sources[renderMaterialId] = (renderMaterial, material);
        }
      }
    }
  }

  private RenderMaterialProxy? ConvertMaterialToRenderMaterialProxy(
    string materialId,
    RenderMaterial? renderMaterial,
    Material? material
  )
  {
    // TY Rhino api for being a bit confused about materials 💖
    SpeckleRenderMaterial? myMaterial = null;
    if (renderMaterial is not null)
    {
      myMaterial = ConvertRenderMaterialToSpeckle(renderMaterial);
    }
    else if (material is not null)
    {
      RenderMaterial? convertedRender = ConvertMaterialToRenderMaterial(material);
      if (convertedRender is not null)
      {
        myMaterial = ConvertRenderMaterialToSpeckle(convertedRender);
      }
    }

    if (myMaterial is null)
    {
      return null;
    }

    RenderMaterialProxy renderMaterialProxy = new()
    {
      value = myMaterial,
      applicationId = materialId,
      objects = new(),
    };

    // POC: we are not attaching source information here, since we do not support material inheritance
    return renderMaterialProxy;
  }

  /// <summary>
  /// Iterates through a given set of rhino objects and layers to collect render materials.
  /// </summary>
  /// <param name="atomicObjects">atomic root objects, including instance objects</param>
  /// <param name="layers">the layers corresponding to collections on the root collection</param>
  /// <returns></returns>
  public List<RenderMaterialProxy> UnpackRenderMaterials(List<RhinoObject> atomicObjects, List<Layer> layers)
  {
    var currentDoc = RhinoDoc.ActiveDoc; // POC: too much right now to interface around

    // Stage 1: unpack materials from objects
    foreach (RhinoObject rootObj in atomicObjects)
    {
      if (rootObj.Attributes.MaterialSource == ObjectMaterialSource.MaterialFromLayer)
      {
        continue;
      }

      // materials are confusing in rhino. we need both render material and material because objects can have either assigned
      RenderMaterial? rhinoRenderMaterial = rootObj.GetRenderMaterial(true);
      Material? rhinoMaterial = rootObj.GetMaterial(true);

      try
      {
        ProcessObjectMaterial(
          rootObj.Id.ToString(),
          rhinoRenderMaterial,
          rhinoMaterial,
          rootObj.Attributes.MaterialSource
        );
      }
      catch (Exception ex) when (!ex.IsFatal())
      {
        _logger.LogError(ex, "Failed to unpack material from Rhino Object");
      }
    }

    // Stage 2: make sure we collect layer materials as well
    foreach (Layer layer in layers)
    {
      // materials are confusing in rhino. we will first try to get layer render material and then material by index if null
      RenderMaterial? rhinoRenderMaterial = layer.RenderMaterial;
      Material? rhinoMaterial =
        layer.RenderMaterialIndex == -1 ? null : currentDoc.Materials[layer.RenderMaterialIndex];

      try
      {
        ProcessObjectMaterial(
          layer.Id.ToString(),
          rhinoRenderMaterial,
          rhinoMaterial,
          ObjectMaterialSource.MaterialFromObject
        );
      }
      catch (Exception ex) when (!ex.IsFatal())
      {
        _logger.LogError(ex, "Failed to unpack materials from Rhino Layer");
      }
    }

    return RenderMaterialProxies.Values.ToList();
  }

  /// <summary>
  /// Reads the image textures of every material <see cref="UnpackRenderMaterials"/> collected. A material is returned
  /// only when its base colour texture is a PNG or JPEG file that can be read; roughness and metalness are optional.
  /// Call after <see cref="UnpackRenderMaterials"/>, on the Rhino main thread.
  /// </summary>
  internal List<RhinoTexturedMaterial> UnpackTexturedMaterials()
  {
    var result = new List<RhinoTexturedMaterial>();
    foreach (var source in Sources)
    {
      string key = source.Key;
      try
      {
        PhysicallyBasedMaterial? pbr = ToPhysicallyBased(source.Value.Render, source.Value.Plain);
        if (pbr is null)
        {
          continue;
        }
        // A material that is not physically based keeps its colour image in the bitmap slot.
        Texture? diffuseTexture =
          pbr.GetTexture(TextureType.PBR_BaseColor) ?? pbr.Material.GetTexture(TextureType.Bitmap);
        RhinoTexture? diffuse = ReadTexture(diffuseTexture, key, "base colour");
        if (diffuse is null)
        {
          if (diffuseTexture is null && pbr.GetTextures().Length > 0)
          {
            _logger.LogInformation("Skipped the textures of '{Material}': it has no base colour texture", key);
          }
          continue;
        }
        result.Add(
          new RhinoTexturedMaterial(
            key,
            RenderMaterialProxies[key].value.name,
            diffuse,
            ReadTexture(pbr.GetTexture(TextureType.PBR_Roughness), key, "roughness"),
            ReadTexture(pbr.GetTexture(TextureType.PBR_Metallic), key, "metalness")
          )
        );
      }
      catch (Exception ex) when (!ex.IsFatal())
      {
        _logger.LogError(ex, "Failed to unpack textures from Rhino material {Material}", key);
      }
    }
    return result;
  }

  private static PhysicallyBasedMaterial? ToPhysicallyBased(RenderMaterial? renderMaterial, Material? material)
  {
    if (renderMaterial is not null)
    {
      return renderMaterial.ConvertToPhysicallyBased(RenderTexture.TextureGeneration.Allow);
    }
    if (material is null)
    {
      return null;
    }
    if (material.IsPhysicallyBased)
    {
      return material.PhysicallyBased;
    }
    Material copy = new();
    copy.CopyFrom(material);
    copy.ToPhysicallyBased();
    return copy.PhysicallyBased;
  }

  private RhinoTexture? ReadTexture(Texture? texture, string materialKey, string slot)
  {
    if (texture is null || !texture.Enabled)
    {
      return null;
    }
    string? path = texture.FileReference?.FullPath;
    if (path is not { Length: > 0 })
    {
      path = texture.FileName;
    }
    if (path is not { Length: > 0 })
    {
      _logger.LogWarning("Skipped the {Slot} texture of '{Material}': it has no image file", slot, materialKey);
      return null;
    }
    string? mimeType = Path.GetExtension(path).ToLowerInvariant() switch
    {
      ".png" => "image/png",
      ".jpg" or ".jpeg" => "image/jpeg",
      _ => null,
    };
    if (mimeType is null)
    {
      _logger.LogWarning(
        "Skipped the {Slot} texture of '{Material}': {File} is not a PNG or JPEG",
        slot,
        materialKey,
        Path.GetFileName(path)
      );
      return null;
    }
    if (!_imageFiles.TryGetValue(path, out byte[]? content))
    {
      content = File.Exists(path) ? File.ReadAllBytes(path) : null;
      _imageFiles[path] = content;
    }
    if (content is null || content.Length == 0)
    {
      _logger.LogWarning("Skipped the {Slot} texture of '{Material}': {File} was not found", slot, materialKey, path);
      return null;
    }

    // Rhino's uvw transform is a 4x4 on (u, v, w, 1); w plays no part in a 2d image lookup.
    var uvw = texture.UvwTransform;
    double[] transform = [uvw.M00, uvw.M01, uvw.M03, uvw.M10, uvw.M11, uvw.M13, 0, 0, 1];
    return new RhinoTexture(
      content,
      mimeType,
      transform,
      texture.WrapU == TextureUvwWrapping.Clamp,
      texture.WrapV == TextureUvwWrapping.Clamp,
      texture.MappingChannelId
    );
  }

  // converts a rhino material to a rhino render material
  private static RenderMaterial? ConvertMaterialToRenderMaterial(Material material)
  {
    // get physically based render material
    Material pbMaterial = material;
    if (!material.IsPhysicallyBased)
    {
      pbMaterial = new();
      pbMaterial.CopyFrom(material);
      pbMaterial.ToPhysicallyBased();
    }

    var result = RenderMaterial.FromMaterial(pbMaterial, null);

    if (result is null)
    {
      // We're seeing some weird behaviour running in the File Importer
      // where RenderMaterial.FromMaterial returns null.
      // Could be related to headless RhinoDoc or windowless RhinoCore (unsure the cause)
      // CreateBasicMaterial appears to work, so we'll use it as fall back
      result = RenderMaterial.CreateBasicMaterial(pbMaterial, null);
    }

    return result;
  }

  private SpeckleRenderMaterial ConvertRenderMaterialToSpeckle(RenderMaterial renderMaterial)
  {
    PhysicallyBasedMaterial pbRenderMaterial = renderMaterial.ConvertToPhysicallyBased(
      RenderTexture.TextureGeneration.Allow
    );

    // get opacity
    // POC: pbr will return opacity = 0 for these because they are not pbr materials, they are transparent materials with IOR. Currently hardcoding 0.2 value in lieu of proper type support in rhino.
    double opacity = (renderMaterial.SmellsLikeGem || renderMaterial.SmellsLikeGlass) ? 0.2 : pbRenderMaterial.Opacity;

    string renderMaterialName = renderMaterial.Name ?? "default"; // default rhino material has no name
    Color diffuse = pbRenderMaterial.BaseColor.AsSystemColor();
    Color emissive = renderMaterial.TypeName.Equals("Emission")
      ? pbRenderMaterial.Material.EmissionColor
      : pbRenderMaterial.Emission.AsSystemColor(); // pbRenderMaterial.emission gives wrong color for emission materials, and material.emissioncolor gives the wrong value for most others *shrug*

    // NOTE: added after CNX-2661, without having file that caused issue hard to say what the issue is
    // api bug / funny model (custom textures) / upgrade from old model (e.g. Rhino 6)? who knows.
    // PBR standard is 0-1. Clamping to valid range. This may indicate texture data is in wrong scale.
    double roughness = pbRenderMaterial.Roughness;
    if (roughness < 0 || roughness > 1)
    {
      _logger.LogWarning("Material '{Name}' has invalid roughness value of {Value}", renderMaterial.Name, roughness);
      roughness = Math.Min(Math.Max(0, roughness), 1); // Math.Clamp() only from C# 8.0
    }

    SpeckleRenderMaterial speckleRenderMaterial = new()
    {
      name = renderMaterialName,
      opacity = opacity,
      metalness = pbRenderMaterial.Metallic,
      roughness = roughness,
      diffuse = diffuse.ToArgb(),
      emissive = emissive.ToArgb(),
      applicationId = renderMaterial.Id.ToString(),
    };

    // add additional dynamic props for rhino material receive
    speckleRenderMaterial["typeName"] = renderMaterial.TypeName;
    speckleRenderMaterial["ior"] = pbRenderMaterial.Material.IndexOfRefraction;
    speckleRenderMaterial["shine"] = pbRenderMaterial.Material.Shine;

    return speckleRenderMaterial;
  }
}
