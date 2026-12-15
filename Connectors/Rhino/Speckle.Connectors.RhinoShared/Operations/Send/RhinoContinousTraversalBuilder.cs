using Microsoft.Extensions.Logging;
using Rhino.DocObjects;
using Speckle.Connectors.Common.Builders;
using Speckle.Connectors.Common.Caching;
using Speckle.Connectors.Common.Conversion;
using Speckle.Connectors.Common.Extensions;
using Speckle.Connectors.Common.Instances;
using Speckle.Connectors.Common.Operations;
using Speckle.Connectors.DUI.Models.Card.SendFilter;
using Speckle.Connectors.Rhino.HostApp;
using Speckle.Connectors.Rhino.HostApp.Properties;
using Speckle.Converters.Common;
using Speckle.Converters.Rhino;
using Speckle.Objects;
using Speckle.Objects.Geometry;
using Speckle.Objects.Other;
using Speckle.Sdk;
using Speckle.Sdk.Logging;
using Speckle.Sdk.Models;
using Speckle.Sdk.Models.Collections;
using Speckle.Sdk.Models.Instances;
using Speckle.Sdk.Pipelines.Progress;
using Speckle.Sdk.Pipelines.Send;
using Layer = Rhino.DocObjects.Layer;
using RhinoDataObject = Speckle.Objects.Data.RhinoObject;

namespace Speckle.Connectors.Rhino.Operations.Send;

/// <summary>
/// NOTE: I am not happy this is a mostly copy paste of the Root object builder, but i'm also not too worried. The main (hot) path
/// should be this one going forward, so we should not touch the og root object builder besides to delete it.
/// Stateless builder object to turn an <see cref="ISendFilter"/> into a <see cref="Base"/> object
/// </summary>
public class RhinoContinuousTraversalBuilder : IRootContinuousTraversalBuilder<RhinoObject>
{
  private readonly IRootToSpeckleConverter _rootToSpeckleConverter;
  private readonly ISendConversionCache _sendConversionCache;
  private readonly IConverterSettingsStore<RhinoConversionSettings> _converterSettings;
  private readonly RhinoLayerUnpacker _layerUnpacker;
  private readonly RhinoInstanceUnpacker _instanceUnpacker;
  private readonly RhinoGroupUnpacker _groupUnpacker;
  private readonly RhinoMaterialUnpacker _materialUnpacker;
  private readonly RhinoColorUnpacker _colorUnpacker;
  private readonly RhinoViewUnpacker _viewUnpacker;
  private readonly PropertiesExtractor _propertiesExtractor;
  private readonly ILogger<RhinoContinuousTraversalBuilder> _logger;
  private readonly ISdkActivityFactory _activityFactory;

  public RhinoContinuousTraversalBuilder(
    IRootToSpeckleConverter rootToSpeckleConverter,
    ISendConversionCache sendConversionCache,
    IConverterSettingsStore<RhinoConversionSettings> converterSettings,
    RhinoLayerUnpacker layerUnpacker,
    RhinoInstanceUnpacker instanceUnpacker,
    RhinoGroupUnpacker groupUnpacker,
    RhinoMaterialUnpacker materialUnpacker,
    RhinoColorUnpacker colorUnpacker,
    RhinoViewUnpacker viewUnpacker,
    PropertiesExtractor propertiesExtractor,
    ILogger<RhinoContinuousTraversalBuilder> logger,
    ISdkActivityFactory activityFactory
  )
  {
    _sendConversionCache = sendConversionCache;
    _converterSettings = converterSettings;
    _layerUnpacker = layerUnpacker;
    _instanceUnpacker = instanceUnpacker;
    _groupUnpacker = groupUnpacker;
    _rootToSpeckleConverter = rootToSpeckleConverter;
    _materialUnpacker = materialUnpacker;
    _colorUnpacker = colorUnpacker;
    _viewUnpacker = viewUnpacker;
    _propertiesExtractor = propertiesExtractor;
    _logger = logger;
    _activityFactory = activityFactory;
  }

  public async Task<RootObjectBuilderResult> Build(
    IReadOnlyList<RhinoObject> rhinoObjects,
    string projectId,
#pragma warning disable CS0618 // The JSON pipeline is obsolete since Speckle.Sdk 2026.9
    SendPipeline sendPipeline,
#pragma warning restore CS0618
    IProgress<CardProgress> onOperationProgressed,
    CancellationToken cancellationToken
  )
  {
    using var activity = _activityFactory.Start("Build");
    // 0 - Init the root
    Collection rootObjectCollection = new() { name = _converterSettings.Current.Document.Name ?? "Unnamed document" };
    rootObjectCollection["units"] = _converterSettings.Current.SpeckleUnits;

    // 1 - Unpack the instances
    UnpackResult<RhinoObject> unpackResults;
    using (var _ = _activityFactory.Start("UnpackSelection"))
    {
      unpackResults = _instanceUnpacker.UnpackSelection(rhinoObjects);
    }

    var (atomicObjects, _, instanceProxies, instanceDefinitionProxies) = unpackResults;
    // POC: we should formalise this, sooner or later - or somehow fix it a bit more
    rootObjectCollection[ProxyKeys.INSTANCE_DEFINITION] = instanceDefinitionProxies; // this won't work re traversal on receive

    // 2 - Unpack the groups
    using (var _ = _activityFactory.Start("Unpack Groups"))
    {
      _groupUnpacker.UnpackGroups(rhinoObjects);
    }
    rootObjectCollection[ProxyKeys.GROUP] = _groupUnpacker.GroupProxies.Values;

    // 3 - Convert atomic objects
    List<SendConversionResult> results = new(atomicObjects.Count);
    int count = 0;
    using (var _ = _activityFactory.Start("Convert all"))
    {
      foreach (RhinoObject rhinoObject in atomicObjects)
      {
        cancellationToken.ThrowIfCancellationRequested();

        // handle layer and store object layer *and all layer parents* to the version layers
        // this is important because we need to unpack colors and materials on intermediate layers that do not have objects as well.
        Layer layer = _converterSettings.Current.Document.Layers[rhinoObject.Attributes.LayerIndex];
        Collection collectionHost = _layerUnpacker.GetHostObjectCollection(layer, rootObjectCollection);

        var result = await ConvertRhinoObject(rhinoObject, collectionHost, instanceProxies, projectId, sendPipeline);
        results.Add(result);

        count++;
        onOperationProgressed.Report(
          new($"Converting objects... ({count:N0} / {atomicObjects.Count:N0})", (double)count / atomicObjects.Count)
        );
      }
    }

    if (results.All(x => x.Status == Status.ERROR))
    {
      throw new SpeckleException("Failed to convert all objects."); // fail fast instead creating empty commit! It will appear as model card error with red color.
    }

    // 4 - Unpack all proxies for the root
    // Get all layers from the created collections on the root object commit for proxy processing
    List<Layer> layers = _layerUnpacker.GetUsedLayers().ToList();

    using (var _ = _activityFactory.Start("UnpackRenderMaterials"))
    {
      rootObjectCollection[ProxyKeys.RENDER_MATERIAL] = _materialUnpacker.UnpackRenderMaterials(atomicObjects, layers);
    }

    using (var _ = _activityFactory.Start("UnpackColors"))
    {
      rootObjectCollection[ProxyKeys.COLOR] = _colorUnpacker.UnpackColors(atomicObjects, layers);
    }

    // 5 - Unpack all other objects for the root
    using (var _ = _activityFactory.Start("UnpackViews"))
    {
      List<Objects.Other.Camera> views = _viewUnpacker.UnpackViews(_converterSettings.Current.Document.NamedViews);
      if (views.Count > 0)
      {
        rootObjectCollection[RootKeys.VIEW] = views;
      }
    }

    await sendPipeline.Process(rootObjectCollection);
    await sendPipeline.WaitForUpload();
    return new RootObjectBuilderResult(rootObjectCollection, results);
  }

  private async Task<SendConversionResult> ConvertRhinoObject(
    RhinoObject rhinoObject,
    Collection collectionHost,
    IReadOnlyDictionary<string, InstanceProxy> instanceProxies,
    string projectId,
#pragma warning disable CS0618 // The JSON pipeline is obsolete since Speckle.Sdk 2026.9
    SendPipeline sendPipeline
#pragma warning restore CS0618
  )
  {
    string applicationId = rhinoObject.Id.ToString();
    string sourceType = rhinoObject.ObjectType.ToString();
    try
    {
      // get from cache or convert:
      // What we actually do here is check if the object has been previously converted AND has not changed.
      // If that's the case, we insert in the host collection just its object reference which has been saved from the prior conversion.
      Base converted;
      if (rhinoObject is InstanceObject)
      {
        converted = instanceProxies[applicationId];
        if (!string.IsNullOrEmpty(rhinoObject.Attributes.Name))
        {
          converted["name"] = rhinoObject.Attributes.Name;
        }
        var instanceProperties = _propertiesExtractor.GetProperties(rhinoObject);
        if (instanceProperties.Count > 0)
        {
          converted["properties"] = instanceProperties;
        }
      }
      else if (_sendConversionCache.TryGetValue(projectId, applicationId, out ObjectReference? value))
      {
        converted = value;
      }
      else
      {
        var rawGeometry = _rootToSpeckleConverter.Convert(rhinoObject);

        List<Base> displayMeshes;
        RawEncoding? rawEncoding = null;

        if (rawGeometry is IDisplayValue<List<Mesh>> hasDisplay && rawGeometry is IRawEncodedObject rawEncoded)
        {
          displayMeshes = hasDisplay.displayValue.Cast<Base>().ToList();
          rawEncoding = rawEncoded.encodedValue;
        }
        else if (rawGeometry is IDisplayValue<List<Mesh>> hasDisplayMeshes)
        {
          displayMeshes = hasDisplayMeshes.displayValue.Cast<Base>().ToList();
        }
        else
        {
          displayMeshes = [rawGeometry];
        }

        var properties = _propertiesExtractor.GetProperties(rhinoObject);
        _propertiesExtractor.AddGeometryProperties(properties, rawGeometry, _converterSettings.Current.SpeckleUnits);

        converted = new RhinoDataObject
        {
          name = !string.IsNullOrEmpty(rhinoObject.Attributes.Name) ? rhinoObject.Attributes.Name : sourceType,
          type = sourceType,
          displayValue = displayMeshes,
          properties = properties,
          units = _converterSettings.Current.SpeckleUnits,
          applicationId = applicationId,
          rawEncoding = rawEncoding,
        };
      }

      // NOTE: this is the main part that differentiate from the main root object builder
      var reference = await sendPipeline.Process(converted).ConfigureAwait(false);

      // add to host
      collectionHost.elements.Add(reference);

      return new(Status.SUCCESS, applicationId, sourceType, reference);
    }
    catch (Exception ex) when (!ex.IsFatal())
    {
      _logger.LogSendConversionError(ex, sourceType);
      return new(Status.ERROR, applicationId, sourceType, null, ex);
    }
  }
}
