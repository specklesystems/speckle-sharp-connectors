using Microsoft.Extensions.DependencyInjection;
using Rhino.Commands;
using Rhino.DocObjects;
using Rhino.PlugIns;
using Speckle.Connectors.Common;
using Speckle.Connectors.Common.Builders;
using Speckle.Connectors.Common.Caching;
using Speckle.Connectors.Common.Instances;
using Speckle.Connectors.Common.Operations;
using Speckle.Connectors.Common.Threading;
using Speckle.Connectors.DUI;
using Speckle.Connectors.DUI.Bindings;
using Speckle.Connectors.DUI.Bridge;
using Speckle.Connectors.DUI.Models.Card.SendFilter;
using Speckle.Connectors.Rhino.Bindings;
using Speckle.Connectors.Rhino.Filters;
using Speckle.Connectors.Rhino.HostApp;
using Speckle.Connectors.Rhino.HostApp.Properties;
using Speckle.Connectors.Rhino.Mapper.Revit;
using Speckle.Connectors.Rhino.Operations.Receive;
using Speckle.Connectors.Rhino.Operations.Send;
using Speckle.Connectors.Rhino.Operations.Send.Settings;
using Speckle.Connectors.Rhino.Plugin;
using Speckle.Converters.Common.ToHost;
using Speckle.Sdk.Models.GraphTraversal;
#if RHINO_MAC
using Speckle.Connectors.DUI.EtoWebView;
#else
using Speckle.Connectors.DUI.WebView;
#endif

namespace Speckle.Connectors.Rhino.DependencyInjection;

public static class ServiceRegistration
{
  public static void AddRhino(this IServiceCollection serviceCollection, bool isConnector)
  {
    if (isConnector)
    {
      // Register instances initialised by Rhino
      serviceCollection.AddSingleton<PlugIn>(SpeckleConnectorsRhinoPlugin.Instance);
      serviceCollection.AddSingleton<Command>(SpeckleConnectorsRhinoCommand.Instance);
      serviceCollection.AddDUI<DefaultThreadContext, RhinoDocumentStore>();
#if RHINO_MAC
      serviceCollection.AddDUIEtoView();
#else
      serviceCollection.AddDUIView();
#endif
    }

    serviceCollection.AddConnectors();

    // Register bindings
    serviceCollection.AddSingleton<IBinding, TestBinding>();
    serviceCollection.AddSingleton<IBinding, ConfigBinding>(); // POC: Easier like this for now, should be cleaned up later
    serviceCollection.AddSingleton<IBinding, AccountBinding>();

    serviceCollection.AddSingleton<IBinding>(sp => sp.GetRequiredService<IBasicConnectorBinding>());
    serviceCollection.AddSingleton<IBasicConnectorBinding, RhinoBasicConnectorBinding>();

    serviceCollection.AddSingleton<IBinding, RhinoSelectionBinding>();
    serviceCollection.AddSingleton<IBinding, RhinoSendBinding>();
    serviceCollection.AddSingleton<IBinding, RhinoReceiveBinding>();
    serviceCollection.AddSingleton<IBinding, RhinoMapperBinding>();

    serviceCollection.AddSingleton<IBinding>(sp => sp.GetRequiredService<IParametersBinding>());
    serviceCollection.AddSingleton<IParametersBinding, RhinoParametersBinding>();
    serviceCollection.AddSingleton<RhinoPropertyUpdater>();

    // register send filters
    serviceCollection.AddScoped<ISendFilter, RhinoSelectionFilter>();
    serviceCollection.AddScoped<IHostObjectBuilder, RhinoHostObjectBuilder>();

    // Speckle 4.0 artefact receive: download + parse the parquet bundle (IArtifactReceiver), then bake it DIRECTLY
    // into the doc via the dedicated IArtifactHostObjectBuilder — no v1 Base reconstruction. Registering both
    // activates the direct-bake artifact branch in ReceiveOperation for 4.0 versions; legacy versions stay on v1.
    // PreferSolids only matters for the reconstruction fallback (unused by the direct builder, which always prefers 3dm).
    serviceCollection.AddScoped<
      Speckle.Sdk.Pipelines.Receive.Artifacts.IArtifactDownloader,
      Speckle.Sdk.Pipelines.Receive.Artifacts.ArtifactDownloader
    >();
    serviceCollection.AddSingleton(new Speckle.Objects.Utils.ArtifactReceiveOptions(PreferSolids: true));
    serviceCollection.AddScoped<IArtifactReceiver, ArtifactReceiver>();
    serviceCollection.AddScoped<IArtifactHostObjectBuilder, RhinoHostObjectArtefactBuilder>();

    // register send settings
    serviceCollection.AddScoped<ToSpeckleSettingsManager>();

    // register send conversion cache
    serviceCollection.AddSingleton<ISendConversionCache, SendConversionCache>();
    serviceCollection.AddSingleton<IAppIdleManager, RhinoIdleManager>();

    // register send operation and dependencies
    serviceCollection.AddScoped<SendOperation<RhinoObject>>();
#pragma warning disable CS0618 // The JSON pipeline is obsolete since Speckle.Sdk 2026.9
    serviceCollection.AddSingleton(DefaultTraversal.CreateTraversalFunc());
#pragma warning restore CS0618

    serviceCollection.AddScoped<IRootObjectBuilder<RhinoObject>, RhinoRootObjectBuilder>();
    serviceCollection.AddScoped<IRootContinuousTraversalBuilder<RhinoObject>, RhinoContinuousTraversalBuilder>();
    // Speckle 4.0 client-side artefact send. The SDK producer types build on every connector TFM (netstandard2.0
    // for the net48 plugin + net8/net10), so this is registered everywhere. Registering it auto-activates
    // SendOperation's SendViaArtifacts path (the ctor param is optional).
    serviceCollection.AddScoped<IBundleBuilder<RhinoObject>, RhinoBundleBuilder>();
    serviceCollection.AddSingleton<
      Speckle.Sdk.Pipelines.Send.Artifacts.IArtifactPipelineFactory,
      Speckle.Sdk.Pipelines.Send.Artifacts.ArtifactPipelineFactory
    >();
    serviceCollection.AddScoped<
      IInstanceObjectsManager<RhinoObject, List<string>>,
      InstanceObjectsManager<RhinoObject, List<string>>
    >();

    // register unpackers and bakers
    serviceCollection.AddScoped<RhinoLayerUnpacker>();
    serviceCollection.AddScoped<RhinoLayerBaker>();

    serviceCollection.AddScoped<RhinoInstanceBaker>();
    serviceCollection.AddScoped<RhinoInstanceUnpacker>();

    serviceCollection.AddScoped<RhinoGroupBaker>();
    serviceCollection.AddScoped<RhinoGroupUnpacker>();

    serviceCollection.AddScoped<RhinoMaterialBaker>();
    serviceCollection.AddScoped<RhinoMaterialUnpacker>();

    serviceCollection.AddScoped<RhinoColorBaker>();
    serviceCollection.AddScoped<RhinoColorUnpacker>();

    serviceCollection.AddScoped<RhinoViewUnpacker>();
    serviceCollection.AddScoped<RhinoViewBaker>();

    serviceCollection.AddScoped<PropertiesExtractor>();
    serviceCollection.AddScoped<RevitMappingResolver>();

    // handling proxified display values
    serviceCollection.AddScoped<IDataObjectInstanceRegistry, DataObjectInstanceRegistry>();
    serviceCollection.AddScoped<DataObjectInstanceGrouper>();

    // register helpers
    serviceCollection.AddScoped<RhinoLayerHelper>();
    serviceCollection.AddScoped<RhinoObjectHelper>();

    // operation progress manager
    serviceCollection.AddSingleton<IOperationProgressManager, OperationProgressManager>();
  }
}
