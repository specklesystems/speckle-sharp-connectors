using System.Diagnostics.Contracts;
using Grasshopper;
using Grasshopper.Kernel;
using Microsoft.Extensions.DependencyInjection;
using Rhino;
using Speckle.Connectors.Common;
using Speckle.Connectors.Common.Builders;
using Speckle.Connectors.Common.Instances;
using Speckle.Connectors.Common.Operations;
using Speckle.Connectors.Common.Operations.Receive;
using Speckle.Connectors.Common.Threading;
using Speckle.Connectors.GrasshopperShared.Components;
using Speckle.Connectors.GrasshopperShared.Components.Operations.Send;
using Speckle.Connectors.GrasshopperShared.HostApp;
using Speckle.Connectors.GrasshopperShared.Operations.Receive;
using Speckle.Connectors.GrasshopperShared.Operations.Send;
using Speckle.Connectors.GrasshopperShared.Parameters;
using Speckle.Connectors.GrasshopperShared.Properties;
using Speckle.Converters.Common;
using Speckle.Converters.Common.ToHost;
using Speckle.Converters.Rhino;
using Speckle.Sdk;
using Speckle.Sdk.Models.GraphTraversal;

namespace Speckle.Connectors.GrasshopperShared.Registration;

public static class ServiceScopeExtensions
{
  public static T Get<T>(this IServiceScope scope)
    where T : notnull => scope.ServiceProvider.GetRequiredService<T>();
}

public class PriorityLoader : GH_AssemblyPriority
{
#nullable disable
  public static ServiceProvider Container { get; set; }

#nullable restore

  public static IServiceScope CreateScopeForActiveDocument()
  {
    // NOTE: introduction of AddVisualizationProperties setting not accounted for in GH, hence hardcoded as true (i.e. "as before")
    var scope = Container.CreateScope();
    var rhinoConversionSettingsFactory = scope.ServiceProvider.GetRequiredService<IRhinoConversionSettingsFactory>();
    scope
      .ServiceProvider.GetRequiredService<IConverterSettingsStore<RhinoConversionSettings>>()
      .Initialize(rhinoConversionSettingsFactory.Create(RhinoDoc.ActiveDoc, true));
    return scope;
  }

  public override GH_LoadingInstruction PriorityLoad()
  {
    Instances.ComponentServer.AddCategoryIcon(ComponentCategories.PRIMARY_RIBBON, Resources.speckle_logo);
    Instances.ComponentServer.AddCategorySymbolName(ComponentCategories.PRIMARY_RIBBON, 'S');

    try
    {
      var services = new ServiceCollection();
      services.Initialize(HostApplications.Grasshopper, GetVersion());
      services.AddRhinoConverters();
      services.AddConnectors();

      // receive
      services.AddTransient<GrasshopperReceiveOperation>();
      // Speckle 4.0 artefact receive: download+parse the parquet bundle. GH has no doc bake / IHostObjectBuilder —
      // GrasshopperArtefactObjectBuilder maps the bundle to the canvas wrapper tree (see ReceiveComponent branch).
      services.AddScoped<
        Speckle.Sdk.Pipelines.Receive.Artifacts.IArtifactDownloader,
        Speckle.Sdk.Pipelines.Receive.Artifacts.ArtifactDownloader
      >();
      services.AddSingleton(new Speckle.Objects.Utils.ArtifactReceiveOptions(PreferSolids: true));
      services.AddScoped<IArtifactReceiver, ArtifactReceiver>();
#pragma warning disable CS0618 // The JSON pipeline is obsolete since Speckle.Sdk 2026.9
      services.AddSingleton(DefaultTraversal.CreateTraversalFunc());
#pragma warning restore CS0618
      services.AddTransient<TraversalContextUnpacker>();
      services.AddScoped<IDataObjectInstanceRegistry, DataObjectInstanceRegistry>();
      services.AddTransient<LocalToGlobalMapHandler>();
      services.AddTransient<IngestionTracker>();

      // send
      services.AddTransient<IRootObjectBuilder<SpeckleCollectionWrapperGoo>, GrasshopperRootObjectBuilder>();
      services.AddTransient<
        IRootContinuousTraversalBuilder<SpeckleCollectionWrapperGoo>,
        GrasshopperContinuousTraversalBuilder
      >();
      // Speckle 4.0 client-side artefact send. Registering this makes SendOperation route GH publishes through the
      // artefact path (SGEO + eav + envelope parquet) with zero component changes; the ctor param is optional so its
      // presence is the only switch.
      services.AddTransient<
        IArtifactRootObjectBuilder<SpeckleCollectionWrapperGoo>,
        GrasshopperArtifactRootObjectBuilder
      >();
      services.AddSingleton<
        Speckle.Sdk.Pipelines.Send.Artifacts.IArtifactPipelineFactory,
        Speckle.Sdk.Pipelines.Send.Artifacts.ArtifactPipelineFactory
      >();
      services.AddTransient<SendOperation<SpeckleCollectionWrapperGoo>>();
      services.AddSingleton<IThreadContext>(new DefaultThreadContext());
      services.AddScoped<
        IInstanceObjectsManager<SpeckleGeometryWrapper, List<string>>,
        InstanceObjectsManager<SpeckleGeometryWrapper, List<string>>
      >(); // each send operation gets its own InstanceObjectsManager instance (scoped = per-operation)

      services.AddScoped<SpeckleConversionContext>();
      Container = services.BuildServiceProvider();
      return GH_LoadingInstruction.Proceed;
    }
    catch (Exception e) when (!e.IsFatal())
    {
      // TODO: Top level exception handling here
      return GH_LoadingInstruction.Abort;
    }
  }

  [Pure]
  private static HostAppVersion GetVersion()
  {
#if RHINO7
    return HostAppVersion.v7;
#elif RHINO8
    return HostAppVersion.v8;
#elif RHINO9
    return HostAppVersion.v9;
#else
#error Compiler directives misconfigured or the host app version is not supported
#endif
  }
}
