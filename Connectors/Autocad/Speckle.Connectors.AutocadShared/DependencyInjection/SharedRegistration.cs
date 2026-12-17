using Autodesk.AutoCAD.DatabaseServices;
using Microsoft.Extensions.DependencyInjection;
using Speckle.Connectors.Autocad.Bindings;
using Speckle.Connectors.Autocad.Filters;
using Speckle.Connectors.Autocad.HostApp;
using Speckle.Connectors.Autocad.Operations.Receive;
using Speckle.Connectors.Autocad.Operations.Send;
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
using Speckle.Connectors.DUI.WebView;
using Speckle.Sdk.Models.GraphTraversal;

namespace Speckle.Connectors.Autocad.DependencyInjection;

public static class SharedRegistration
{
  public static void AddAutocadBase(this IServiceCollection serviceCollection)
  {
    // Pre-load IronCompress's native Zstd lib (net48 only) at startup so BOTH the artefact send and receive paths can
    // (de)compress parquet — receive reads the bundle before the host builder runs. No-op on net8+.
    ZstdNativeLoader.Ensure();

    serviceCollection.AddConnectors();
    serviceCollection.AddDUI<DefaultThreadContext, AutocadDocumentStore>();
    serviceCollection.AddDUIView();

    // Register other connector specific types
    serviceCollection.AddTransient<TransactionContext>();
    serviceCollection.AddSingleton(new AutocadDocumentManager()); // TODO: Dependent to TransactionContext, can be moved to AutocadContext
    serviceCollection.AddSingleton<AutocadContext>();

    // Unpackers and builders
    serviceCollection.AddScoped<AutocadLayerUnpacker>();
    serviceCollection.AddScoped<AutocadLayerBaker>();

    serviceCollection.AddScoped<AutocadInstanceUnpacker>();
    serviceCollection.AddScoped<AutocadInstanceBaker>();

    serviceCollection.AddScoped<AutocadGroupUnpacker>();
    serviceCollection.AddScoped<AutocadGroupBaker>();

    serviceCollection.AddScoped<AutocadColorUnpacker>();
    serviceCollection.AddScoped<IAutocadColorBaker, AutocadColorBaker>();

    serviceCollection.AddScoped<AutocadMaterialUnpacker>();
    serviceCollection.AddScoped<IAutocadMaterialBaker, AutocadMaterialBaker>();

    serviceCollection.AddSingleton<IAppIdleManager, AutocadIdleManager>();

    // operation progress manager
    serviceCollection.AddSingleton<IOperationProgressManager, OperationProgressManager>();

    // Register bindings
    serviceCollection.AddSingleton<IBinding, TestBinding>();
    serviceCollection.AddSingleton<IBinding, AccountBinding>();
    serviceCollection.AddSingleton<IBinding, AutocadSelectionBinding>();
    serviceCollection.AddSingleton<IBinding>(sp => sp.GetRequiredService<IBasicConnectorBinding>());
    serviceCollection.AddSingleton<IBasicConnectorBinding, AutocadBasicConnectorBinding>();
    serviceCollection.AddSingleton<IBinding, ConfigBinding>();
  }

  public static void LoadSend(this IServiceCollection serviceCollection)
  {
    // Operations
    serviceCollection.AddScoped<SendOperation<AutocadRootObject>>();

    // register send filters
    serviceCollection.AddTransient<ISendFilter, AutocadSelectionFilter>();

    // register send conversion cache
    serviceCollection.AddSingleton<ISendConversionCache, SendConversionCache>();
    serviceCollection.AddScoped<
      IInstanceObjectsManager<AutocadRootObject, List<Entity>>,
      InstanceObjectsManager<AutocadRootObject, List<Entity>>
    >();

    // Speckle 4.0 client-side artefact send (SGEO + raw SAT + eav + envelope parquet). Registering the builder makes
    // SendOperation route AutoCAD/Civil3D/Plant3D sends through the artefact path (the ctor param is optional). The SDK
    // producer builds on netstandard2.0, so this is registered on every TFM (incl. net48), like Rhino.
    serviceCollection.AddScoped<IArtifactRootObjectBuilder<AutocadRootObject>, AutocadArtifactRootObjectBuilder>();
    serviceCollection.AddSingleton<
      Speckle.Sdk.Pipelines.Send.Artifacts.IArtifactPipelineFactory,
      Speckle.Sdk.Pipelines.Send.Artifacts.ArtifactPipelineFactory
    >();
  }

  public static void LoadReceive(this IServiceCollection serviceCollection)
  {
    // traversal
#pragma warning disable CS0618 // The JSON pipeline is obsolete since Speckle.Sdk 2026.9
    serviceCollection.AddSingleton(DefaultTraversal.CreateTraversalFunc());
#pragma warning restore CS0618

    // Object Builders
    serviceCollection.AddScoped<IHostObjectBuilder, AutocadHostObjectBuilder>();

    // Speckle 4.0 artefact receive: download the parquet bundle + native bake (SGEO meshes / SAT solids, Base-free).
    // Registering both the receiver and the host builder activates the direct-bake branch in ReceiveOperation; legacy
    // (non-4.0) versions fall back to the v1 IHostObjectBuilder. PreferSolids = true (AutoCAD imports SAT natively).
    serviceCollection.AddScoped<
      Speckle.Sdk.Pipelines.Receive.Artifacts.IArtifactDownloader,
      Speckle.Sdk.Pipelines.Receive.Artifacts.ArtifactDownloader
    >();
    serviceCollection.AddSingleton(new Speckle.Objects.Utils.ArtifactReceiveOptions(PreferSolids: true));
    serviceCollection.AddScoped<IArtifactReceiver, ArtifactReceiver>();
    serviceCollection.AddScoped<IArtifactHostObjectBuilder, AutocadHostObjectArtefactBuilder>();

    // Register bindings
    serviceCollection.AddSingleton<IBinding, AutocadReceiveBinding>();
  }
}
