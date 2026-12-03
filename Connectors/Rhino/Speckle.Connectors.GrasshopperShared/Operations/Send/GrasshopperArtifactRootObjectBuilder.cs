using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Speckle.Connectors.Common.Builders;
using Speckle.Connectors.Common.Conversion;
using Speckle.Connectors.Common.Diagnostics;
using Speckle.Connectors.Common.Instances;
using Speckle.Connectors.Common.Operations;
using Speckle.Connectors.Common.Threading;
using Speckle.Connectors.GrasshopperShared.HostApp;
using Speckle.Connectors.GrasshopperShared.Parameters;
using Speckle.Converters.Common;
using Speckle.Converters.Rhino;
using Speckle.DoubleNumerics;
using Speckle.Objects;
using Speckle.Objects.Other;
using Speckle.Objects.Utils;
using Speckle.Sdk;
using Speckle.Sdk.Common;
using Speckle.Sdk.Credentials;
using Speckle.Sdk.Models;
using Speckle.Sdk.Pipelines;
using Speckle.Sdk.Pipelines.Progress;
using Speckle.Sdk.Pipelines.Send.Artifacts;
using Path = System.IO.Path;
using SOG = Speckle.Objects.Geometry;
using SpecContainer = Speckle.Bundle.Spec.Container;
using SpecMaterial = Speckle.Bundle.Spec.Material;
#if !NETFRAMEWORK && !RHINO_MAC
using System.IO;
#endif

namespace Speckle.Connectors.GrasshopperShared.Operations.Send;

/// <summary>
/// Speckle 4.0 send path for Grasshopper: instead of assembling a <see cref="Speckle.Sdk.Models.Collections.Collection"/>
/// graph from the wrapper tree and serializing it, this walks the same wrapper tree and drives the SDK
/// <see cref="ObjectsArtifactPipeline"/> to write the client-side artefact triple directly — <c>geometries.parquet</c>
/// (SGEO blobs + raw 3dm solid blobs), <c>eav.*.parquet</c> (properties), <c>envelope.*.parquet</c> (the collection /
/// material / instance topology graph) — then uploads via <see cref="ArtifactPipeline"/>.
/// </summary>
/// <remarks>
/// <para>The receive-side of GH is unchanged; this only replaces what happens after <c>SendOperation</c> picks the
/// artefact path (registering this builder in <c>PriorityLoader</c> is the only switch — no component/UX change).</para>
/// <para>It walks the wrapper tree directly (NOT the v1 <c>GrasshopperRootObjectBuilder.Unwrap</c> that builds a
/// <c>Collection</c> Base graph): collections → <c>AddCollection</c>/<c>InCollection</c>, data objects + geometry →
/// <c>AddGeometry</c>/<c>AddRawGeometry</c>+<c>Display</c>/<c>Solid</c>, and it reuses the existing
/// <see cref="GrasshopperColorPacker"/>/<see cref="GrasshopperMaterialPacker"/>/<see cref="GrasshopperBlockPacker"/>
/// to derive the render-material/color/instance-definition edges (HAS_MATERIAL / HAS_COLOR / DEFINES /
/// DISPLAY_INSTANCE). Geometry is unwrapped with the shared <see cref="GrasshopperSendUnwrapper"/> (same clean Speckle
/// object + raw 3dm encoding the Rhino connector produces), so the SGEO path is identical to Rhino's.</para>
/// <para><b>Threading.</b> Unlike the Rhino builder there is no UI/worker split: GH hands the builder pure-Speckle
/// wrappers (converted at component solve time) and <c>SendOperation.Send</c> already runs on GH's async worker thread,
/// so the whole build+upload runs on the worker (no UI SynchronizationContext → the sync-over-async parquet IO can't
/// deadlock). The build is still wrapped in <c>RunOnWorkerAsync</c> defensively (a no-op when already off-UI).</para>
/// </remarks>
public class GrasshopperArtifactRootObjectBuilder(
  IInstanceObjectsManager<SpeckleGeometryWrapper, List<string>> instanceObjectsManager,
  IConverterSettingsStore<RhinoConversionSettings> converterSettings,
  IThreadContext threadContext,
  IArtifactPipelineFactory artifactPipelineFactory,
  ISpeckleApplication speckleApplication
) : IArtifactRootObjectBuilder<SpeckleCollectionWrapperGoo>
{
  public async Task<ArtifactBuildResult> BuildAndUpload(
    IReadOnlyList<SpeckleCollectionWrapperGoo> objects,
    string projectId,
    string ingestionId,
    string versionId,
    Account account,
    IProgress<CardProgress> onOperationProgressed,
    CancellationToken cancellationToken
  )
  {
    var outputDir = Path.Combine(Path.GetTempPath(), "Speckle", "artifacts", versionId);
    Directory.CreateDirectory(outputDir);

    using var session = ArtefactSessionLog.Start("Grasshopper", ArtefactDirection.Send, projectId, null, versionId);

    return await threadContext.RunOnWorkerAsync(async () =>
    {
      BundleResult built;
      using (session.Phase("Write"))
      {
        built = WriteBundle(objects, session, versionId, outputDir, onOperationProgressed, cancellationToken);
      }

      using var pipeline = artifactPipelineFactory.CreateInstance(
        projectId,
        ingestionId,
        versionId,
        account,
        outputDir,
        cancellationToken
      );

      onOperationProgressed.Report(new("Uploading...", null));
      string finalVersionId;
      using (session.Phase("Upload"))
      {
        finalVersionId = await pipeline
          .UploadFilesAsync(built.Bundle, built.RootId, built.ObjectCount)
          .ConfigureAwait(false);
      }

      return new ArtifactBuildResult(finalVersionId, built.RootId, built.Results);
    });
  }

  [SuppressMessage("Maintainability", "CA1506:Avoid excessive class coupling")]
  private BundleResult WriteBundle(
    IReadOnlyList<SpeckleCollectionWrapperGoo> objects,
    ArtefactSessionLog session,
    string versionId,
    string outputDir,
    IProgress<CardProgress> onOperationProgressed,
    CancellationToken cancellationToken
  )
  {
    ZstdNativeLoader.Ensure(); // net48: ensure the parquet Zstd native is loaded (no-op on net8+)
    using var pipeline = new ObjectsArtifactPipeline(outputDir, versionId, producer: speckleApplication);
    var units = converterSettings.Current.SpeckleUnits;

    // Reused as-is from the v1 send path — they derive the color/material/instance proxies whose `.objects` arrays are
    // the artefact HAS_MATERIAL / HAS_COLOR / DEFINES / DISPLAY_INSTANCE edges (keyed by applicationId).
    var colorPacker = new GrasshopperColorPacker();
    var materialPacker = new GrasshopperMaterialPacker();
    var blockPacker = new GrasshopperBlockPacker(instanceObjectsManager);

    var geometryKsByAppId = new Dictionary<string, List<int>>(StringComparer.Ordinal);
    var instanceKByAppId = new Dictionary<string, int>(StringComparer.Ordinal);
    var instanceObjectKByAppId = new Dictionary<string, int>(StringComparer.Ordinal);
    var objectKByAppId = new Dictionary<string, int>(StringComparer.Ordinal);
    var pendingRelations = new List<PendingRelation>();
    var results = new List<SendConversionResult>();

    // Deep-copy so the walk (which stamps applicationIds + drives the block packer) never mutates canvas objects.
    var rootGoo = (SpeckleCollectionWrapperGoo)objects[0].Duplicate();
    var root = rootGoo.Value;
    root.Name = "Grasshopper Model";

    var ctx = new WalkContext(
      pipeline,
      units,
      colorPacker,
      materialPacker,
      blockPacker,
      geometryKsByAppId,
      instanceKByAppId,
      instanceObjectKByAppId,
      objectKByAppId,
      pendingRelations,
      results,
      session,
      onOperationProgressed,
      cancellationToken
    );
    // Model-wide properties ride eav.model - object-less rows, so no synthetic object needed.
    if (root is SpeckleRootCollectionWrapper { Properties: { Count: > 0 } modelProps })
    {
      EmitModelProperties(pipeline, session, modelProps, null);
    }

    WalkCollection(ctx, root, null);

    EmitValueNodes(
      pipeline,
      colorPacker,
      materialPacker,
      blockPacker,
      geometryKsByAppId,
      instanceKByAppId,
      instanceObjectKByAppId
    );

    // Canvas-authored relations, collected off the wrappers during the walk, resolve their targets by applicationId
    // once every object K exists - same timing as the proxies above.
    int relationCount = EmitRelations(ctx);

    // Default scene view: the GH collection tree (IN_COLLECTION); the CONTAINER parent chain carries the nesting.
    pipeline.AddSceneView(new SceneView(0, "Default", true, new[] { SceneViewKey.Rel(RelKind.InCollection) }));

    pipeline.Complete();

    var bundle = Directory
      .EnumerateFiles(outputDir, versionId + ".*")
      .Where(p => p.EndsWith(".parquet", StringComparison.Ordinal))
      .ToDictionary(p => Path.GetFileName(p)!, p => p, StringComparer.Ordinal);

    var objectCount = results.Count(r => r.Status == Status.SUCCESS);
    var rootId = $"binary-{versionId}";

    session.SetStat("files", bundle.Count);
    session.SetStat("objects", objectCount);
    session.SetStat("materials", materialPacker.RenderMaterialProxies.Count);
    session.SetStat("definitions", blockPacker.InstanceDefinitionProxies.Count);
    session.SetStat("relations", relationCount);
    return new BundleResult(bundle, rootId, objectCount, results);
  }

  // ── walk (wrapper tree → pipeline calls) ──────────────────────────────────────────────────────────────
  private void WalkCollection(WalkContext ctx, SpeckleCollectionWrapper collWrapper, int? parentCollK)
  {
    ctx.CancellationToken.ThrowIfCancellationRequested();
    collWrapper.ApplicationId ??= collWrapper.GetSpeckleApplicationId();
    // GH data-tree topology rides nodes.gh_topology, the column the spec carves out for it. It used to need a
    // synthetic object; the objects table is for real objects [ENG-9291].
    int collK = ctx.Pipeline.AddCollection(
      collWrapper.ApplicationId,
      new SpecContainer(
        collWrapper.Name,
        parentCollK,
        "Collection",
        collWrapper.Topology is { Length: > 0 } topology ? topology : null
      )
    );

    // collection-level color/material are collected for parity with the v1 walk; they resolve to no geometry K and are
    // therefore not emitted as HAS_* edges (same as Rhino's layer-level materials).
    ctx.ColorPacker.ProcessColor(collWrapper.ApplicationId, collWrapper.Color);
    ctx.MaterialPacker.ProcessMaterial(collWrapper.ApplicationId, collWrapper.Material);

    int ord = 0;
    foreach (var element in collWrapper.Elements)
    {
      switch (element)
      {
        case null:
          continue;
        case SpeckleCollectionWrapper child:
          WalkCollection(ctx, child, collK);
          break;
        case SpeckleBlockInstanceWrapper instance: // must precede SpeckleGeometryWrapper (it is a subtype)
          EmitInstance(ctx, instance, collK, ord++);
          break;
        case SpeckleDataObjectWrapper dataObject:
          EmitDataObject(ctx, dataObject, collK, ord++);
          break;
        case SpeckleGeometryWrapper geometry:
          EmitGeometryObject(ctx, geometry, collK, ord++);
          break;
      }
    }
  }

  // A standalone geometry object (also used for block-definition member geometry): object = its own display geometry.
  // Definition members render ONLY through their definition (DEFINES); pass isDefinitionMember to suppress the
  // standalone top-level edges (IN_COLLECTION / DISPLAY / SOLID) while still registering the geometry K for DEFINES.
  private void EmitGeometryObject(
    WalkContext ctx,
    SpeckleGeometryWrapper wrapper,
    int collK,
    int ord,
    bool isDefinitionMember = false
  )
  {
    var sw = Stopwatch.StartNew();
    string sourceType = wrapper.Base.speckle_type;
    try
    {
      Base clean = GrasshopperSendUnwrapper.UnwrapGeometry(wrapper);
      string appId = clean.applicationId.NotNull();
      int objK = ctx.Pipeline.InternObject(appId);
      if (!isDefinitionMember)
      {
        ctx.Pipeline.InCollection(objK, collK, ord);
        ctx.RegisterObject(appId, objK, wrapper); // a definition member has no placement of its own to relate
      }
      AddObjectProperties(
        ctx,
        appId,
        wrapper,
        PropertiesOf(clean),
        RootScalars(clean.speckle_type, wrapper.Name, ctx.Units, sourceType)
      );

      int displayOrd = 0;
      int solidOrd = 0;
      EmitGeometryFragments(ctx, objK, appId, clean, ref displayOrd, ref solidOrd, isDefinitionMember);

      ctx.ColorPacker.ProcessColor(appId, wrapper.Color);
      ctx.MaterialPacker.ProcessMaterial(appId, wrapper.Material);

      ctx.Results.Add(new(Status.SUCCESS, appId, sourceType, clean));
      ctx.Session.RecordObject(appId, sourceType, Status.SUCCESS, null, sw.ElapsedMilliseconds);
    }
    catch (Exception ex) when (!ex.IsFatal())
    {
      ctx.Results.Add(new(Status.ERROR, wrapper.ApplicationId ?? "?", sourceType, null, ex));
      ctx.Session.RecordObject(
        wrapper.ApplicationId ?? "?",
        sourceType,
        Status.ERROR,
        ex.Message,
        sw.ElapsedMilliseconds
      );
    }
  }

  // A data object: one interned object whose display geometry are its child geometry wrappers.
  private void EmitDataObject(WalkContext ctx, SpeckleDataObjectWrapper wrapper, int collK, int ord)
  {
    var sw = Stopwatch.StartNew();
    string appId = wrapper.DataObject.applicationId ?? wrapper.ApplicationId ?? Guid.NewGuid().ToString();
    string sourceType = wrapper.DataObject.speckle_type;
    try
    {
      int objK = ctx.Pipeline.InternObject(appId);
      ctx.Pipeline.InCollection(objK, collK, ord);
      ctx.RegisterObject(appId, objK, wrapper);
      AddObjectProperties(
        ctx,
        appId,
        wrapper,
        wrapper.DataObject.properties ?? s_emptyProps,
        RootScalars(wrapper.DataObject.speckle_type, wrapper.Name, ctx.Units, sourceType)
      );

      int displayOrd = 0;
      int solidOrd = 0;
      foreach (var geometryWrapper in wrapper.Geometries)
      {
        Base clean = GrasshopperSendUnwrapper.UnwrapGeometry(geometryWrapper);
        string geometryAppId = geometryWrapper.ApplicationId ?? clean.applicationId ?? $"{appId}:g";
        EmitGeometryFragments(ctx, objK, geometryAppId, clean, ref displayOrd, ref solidOrd);
        ctx.ColorPacker.ProcessColor(geometryAppId, geometryWrapper.Color);
        ctx.MaterialPacker.ProcessMaterial(geometryAppId, geometryWrapper.Material);
      }

      ctx.Results.Add(new(Status.SUCCESS, appId, sourceType, wrapper.DataObject));
      ctx.Session.RecordObject(appId, sourceType, Status.SUCCESS, null, sw.ElapsedMilliseconds);
    }
    catch (Exception ex) when (!ex.IsFatal())
    {
      ctx.Results.Add(new(Status.ERROR, appId, sourceType, null, ex));
      ctx.Session.RecordObject(appId, sourceType, Status.ERROR, ex.Message, sw.ElapsedMilliseconds);
    }
  }

  // Block instance: registers (this + nested definitions) via the block packer, emits the instance node(s), and emits
  // the definition member geometry so DEFINES/DEFINES_INSTANCE can resolve in EmitValueNodes.
  private void EmitInstance(WalkContext ctx, SpeckleBlockInstanceWrapper instance, int collK, int ord)
  {
    var sw = Stopwatch.StartNew();
    var definitionObjects = ctx.BlockPacker.ProcessInstance(instance);
    string appId = instance.ApplicationId ?? Guid.NewGuid().ToString();
    const string SOURCE_TYPE = "Instance (Block)";
    try
    {
      EmitInstanceNode(ctx, instance, collK, ord);

      if (definitionObjects != null)
      {
        foreach (var definitionObject in definitionObjects)
        {
          // nested instances are already registered by ProcessInstance above → emit their node only.
          if (definitionObject is SpeckleBlockInstanceWrapper nested)
          {
            EmitInstanceNode(ctx, nested, collK, ord, isNested: true);
          }
          else
          {
            // A block-definition member renders ONLY through its definition (DEFINES, via a placed instance's
            // transform) — emit its geometry K so DEFINES resolves, but NO top-level DISPLAY / SOLID / IN_COLLECTION.
            EmitGeometryObject(ctx, definitionObject, collK, ord, isDefinitionMember: true);
          }
        }
      }

      ctx.Results.Add(new(Status.SUCCESS, appId, SOURCE_TYPE, instance.InstanceProxy));
      ctx.Session.RecordObject(appId, SOURCE_TYPE, Status.SUCCESS, null, sw.ElapsedMilliseconds);
    }
    catch (Exception ex) when (!ex.IsFatal())
    {
      ctx.Results.Add(new(Status.ERROR, appId, SOURCE_TYPE, null, ex));
      ctx.Session.RecordObject(appId, SOURCE_TYPE, Status.ERROR, ex.Message, sw.ElapsedMilliseconds);
    }
  }

  // Emits pipeline calls for an already-registered instance (object → INSTANCE node via DISPLAY_INSTANCE).
  //
  // A NESTED instance is a member of its parent definition and reaches the scene only through that definition's
  // DEFINES_INSTANCE, applied under the parent placement's transform. Giving it IN_COLLECTION and its own
  // DISPLAY_INSTANCE would place it a second time, at its definition-local transform: Grasshopper filters that
  // duplicate out on receive, but the Viewer, Rhino and AutoCAD do not, so they draw it twice - once in place and
  // once adrift near the origin [ENG-9161]. The INSTANCE node itself is still emitted, since DEFINES_INSTANCE
  // needs something to point at.
  private void EmitInstanceNode(
    WalkContext ctx,
    SpeckleBlockInstanceWrapper instance,
    int collK,
    int ord,
    bool isNested = false
  )
  {
    string appId = instance.ApplicationId.NotNull();
    if (ctx.InstanceKByAppId.ContainsKey(appId))
    {
      return; // a shared nested definition can be reached twice; place it once
    }
    int objK = ctx.Pipeline.InternObject(appId);
    if (!isNested)
    {
      ctx.Pipeline.InCollection(objK, collK, ord);
    }
    AddObjectProperties(
      ctx,
      appId,
      instance,
      PropertiesOf(instance.InstanceProxy),
      RootScalars(instance.InstanceProxy.speckle_type, instance.Name, ctx.Units, "Instance (Block)")
    );
    int defK = ctx.Pipeline.AddDefinition(instance.InstanceProxy.definitionId, null);
    int instK = ctx.Pipeline.AddInstance(
      appId,
      defK,
      Flatten(instance.InstanceProxy.transform),
      instance.InstanceProxy.units
    );
    if (!isNested)
    {
      ctx.Pipeline.DisplayInstance(objK, instK, 0);
    }

    // A placement's own colour and material hang off its OBJECT K, not any geometry — EmitValueNodes turns these
    // into OBJECT_HAS_COLOR / OBJECT_HAS_MATERIAL [bundle-spec rels 27/26] [ENG-9163].
    ctx.ColorPacker.ProcessColor(appId, instance.Color);
    ctx.MaterialPacker.ProcessMaterial(appId, instance.Material);

    ctx.InstanceKByAppId[appId] = instK;
    ctx.InstanceObjectKByAppId[appId] = objK;
    ctx.RegisterObject(appId, objK, instance);
  }

  // ── relations (canvas-authored object→object edges) — after the walk so the target has an object K [ENG-9475] ──
  //
  // A wrapper carries its OUTGOING relations (SpeckleWrapper.Relations); RegisterObject queues them with the source K
  // as the walk places each object, and this resolves the targets once every K exists. Resolution is deliberately
  // local rather than PlacementTopology: that helper derives edges from one element's owner/host/room ids,
  // Revit-shaped, and knows no IN_ASSEMBLY. Here the rules are just: exact duplicates collapse, a dangling target drops
  // the edge, a second parent or host keeps the first. Each drop is reported as a WARNING result under
  // SpeckleRelation.SOURCE_TYPE, which Publish turns into one runtime warning - object counts only tally SUCCESS, so
  // these never inflate them.
  //
  // Ordinals follow arrival order: SUBELEMENT per parent, IN_ASSEMBLY per assembly (ord 0 = the main member).
  // CONNECTS_TO carries a scope, not an ordinal, and canvas edges are unscoped (0).
  private static int EmitRelations(WalkContext ctx)
  {
    var seen = new HashSet<(SpeckleRelationType, string, string)>();
    var parentByChild = new Dictionary<string, string>(StringComparer.Ordinal);
    var hostByHosted = new Dictionary<string, string>(StringComparer.Ordinal);
    var nextChildOrd = new Dictionary<int, int>();
    var nextMemberOrd = new Dictionary<int, int>();
    int written = 0;

    foreach (var pending in ctx.PendingRelations)
    {
      var relation = pending.Relation;
      if (!seen.Add((relation.Type, pending.SourceId, relation.TargetId)))
      {
        continue; // the same edge wired twice is one edge
      }

      if (!ctx.ObjectKByAppId.TryGetValue(relation.TargetId, out int dstK))
      {
        Drop(ctx, pending, $"{relation.Info.TargetName} is not among the published objects");
        continue;
      }
      int srcK = pending.SourceK;

      switch (relation.Type)
      {
        case SpeckleRelationType.Subelement:
          if (parentByChild.TryGetValue(relation.TargetId, out var parent))
          {
            Drop(ctx, pending, $"child already has a parent ({parent}); one parent per child");
            continue;
          }
          parentByChild[relation.TargetId] = pending.SourceId;
          ctx.Pipeline.Subelement(srcK, dstK, NextOrd(nextChildOrd, srcK));
          break;

        case SpeckleRelationType.HostedOn:
          if (hostByHosted.TryGetValue(pending.SourceId, out var host))
          {
            Drop(ctx, pending, $"element already has a host ({host}); one host per element");
            continue;
          }
          hostByHosted[pending.SourceId] = relation.TargetId;
          ctx.Pipeline.HostedOn(srcK, dstK);
          break;

        case SpeckleRelationType.ConnectsTo:
          ctx.Pipeline.ConnectsTo(srcK, dstK);
          break;

        case SpeckleRelationType.InAssembly:
          ctx.Pipeline.InAssembly(srcK, dstK, NextOrd(nextMemberOrd, dstK));
          break;

        default:
          Drop(ctx, pending, $"relation type {relation.Type} has no writer");
          continue;
      }

      written++;
    }

    return written;
  }

  private static int NextOrd(Dictionary<int, int> counters, int ownerK)
  {
    counters.TryGetValue(ownerK, out int ord);
    counters[ownerK] = ord + 1;
    return ord;
  }

  private static void Drop(WalkContext ctx, PendingRelation pending, string reason)
  {
    ctx.Results.Add(
      new SendConversionResult(
        Status.WARNING,
        $"{pending.SourceName ?? pending.SourceId} {pending.Relation}",
        SpeckleRelation.SOURCE_TYPE,
        null,
        new SpeckleException(reason)
      )
    );
    ctx.Session.Increment("relationsDropped");
  }

  // Splits a clean Speckle object into its lossless raw 3dm SOLID blob (if any) + DISPLAY geometry; records the display
  // geometry K(s) under geometryAppId so HAS_MATERIAL/HAS_COLOR/DEFINES resolve. Mirrors the Rhino artefact builder.
  private static void EmitGeometryFragments(
    WalkContext ctx,
    int objK,
    string geometryAppId,
    Base clean,
    ref int displayOrd,
    ref int solidOrd,
    bool isDefinitionMember = false
  )
  {
    List<Base> displayGeometry;
    RawEncoding? rawEncoding = null;
    if (clean is IDisplayValue<List<SOG.Mesh>> hasDisplay && clean is SOG.IRawEncodedObject rawEncoded)
    {
      displayGeometry = hasDisplay.displayValue.Cast<Base>().ToList();
      rawEncoding = rawEncoded.encodedValue;
    }
    else if (clean is IDisplayValue<List<SOG.Mesh>> hasDisplayMeshes)
    {
      displayGeometry = hasDisplayMeshes.displayValue.Cast<Base>().ToList();
    }
    else
    {
      displayGeometry = [clean];
    }

    // The authoritative 3dm blob, kept verbatim so a closed Brep, Extrusion or SubD comes back as itself rather than
    // as its display mesh. A standalone object links it with a SOLID edge; a definition member has no standalone
    // placement, so its solid rides DEFINES instead - added to gKs below, alongside the display meshes, and the
    // receiver prefers it per member [ENG-9160]. Mirrors RhinoBundleBuilder.
    int? memberSolidK = null;
    if (rawEncoding is not null && rawEncoding.format == RawEncodingFormats.RHINO_3DM)
    {
      byte[] solidBytes = Convert.FromBase64String(rawEncoding.contents);
      int solidK = ctx.Pipeline.AddRawGeometry($"{geometryAppId}:solid", solidBytes, RawEncodingFormats.RHINO_3DM);
      if (isDefinitionMember)
      {
        memberSolidK = solidK;
      }
      else
      {
        ctx.Pipeline.Solid(objK, solidK, solidOrd++);
      }
    }

    // One geometry can be walked twice - bare in a collection and again as a member of an object - and both objects
    // genuinely display it. The DISPLAY edges below are per-object so both are right, but the K must be listed once:
    // EmitValueNodes multiplies this list by the packer's object ids, so a repeat squares the appearance [ENG-9382].
    var gKs = ctx.GeometryKsByAppId.TryGetValue(geometryAppId, out var existing)
      ? existing
      : ctx.GeometryKsByAppId[geometryAppId] = new List<int>();

    if (memberSolidK is int msk && !gKs.Contains(msk))
    {
      gKs.Add(msk);
    }

    int fragOrd = 0;
    foreach (Base fragment in displayGeometry)
    {
      string gAppId = fragment.applicationId ?? $"{geometryAppId}:g{fragOrd++}";
      int gK = ctx.Pipeline.AddGeometry(gAppId, fragment);
      if (!isDefinitionMember)
      {
        ctx.Pipeline.Display(objK, gK, displayOrd++); // members render only via DEFINES through a placed instance's transform
      }
      if (!gKs.Contains(gK))
      {
        gKs.Add(gK);
      }
    }
  }

  // ── value nodes (definitions / materials / colors) — after the walk so referenced geometry/instances exist ──
  private static void EmitValueNodes(
    ObjectsArtifactPipeline pipeline,
    GrasshopperColorPacker colorPacker,
    GrasshopperMaterialPacker materialPacker,
    GrasshopperBlockPacker blockPacker,
    Dictionary<string, List<int>> geometryKsByAppId,
    Dictionary<string, int> instanceKByAppId,
    Dictionary<string, int> instanceObjectKByAppId
  )
  {
    foreach (var defProxy in blockPacker.InstanceDefinitionProxies.Values)
    {
      int defK = pipeline.AddDefinition(defProxy.applicationId.NotNull(), defProxy.name);
      int memberOrd = 0;
      foreach (var memberId in defProxy.objects)
      {
        if (instanceKByAppId.TryGetValue(memberId, out var instK))
        {
          pipeline.DefinesInstance(defK, instK, memberOrd);
        }
        else if (geometryKsByAppId.TryGetValue(memberId, out var memberGKs))
        {
          // All geometry of one member shares its member ordinal, so receive can group the member's authoritative solid
          // + its display mesh(es) and pick the solid over its shadow (mirrors RhinoBundleBuilder).
          foreach (var gK in memberGKs)
          {
            pipeline.Defines(defK, gK, memberOrd);
          }
        }
        memberOrd++;
      }
    }

    foreach (var materialProxy in materialPacker.RenderMaterialProxies.Values)
    {
      var value = materialProxy.value;
      int matK = pipeline.AddMaterial(
        materialProxy.applicationId.NotNull(),
        new SpecMaterial(
          value.name,
          value.diffuse,
          value.opacity,
          value.metalness,
          value.roughness,
          value.emissive,
          value["ior"] as double? // dynamic prop (v1 unpacker convention); null when the host has no IOR [ENG-8791]
        )
      );
      // Distinct: the packer appends per walk, so geometry reached twice lists its id twice
      foreach (var objectId in materialProxy.objects.Distinct())
      {
        if (geometryKsByAppId.TryGetValue(objectId, out var gKs))
        {
          foreach (var gK in gKs)
          {
            pipeline.HasMaterial(gK, matK);
          }
        }
        else if (instanceKByAppId.ContainsKey(objectId))
        {
          // a placement paints its own material: no geometry of its own, so it lives on the object plane as
          // OBJECT_HAS_MATERIAL [bundle-spec rel 26] — the retired HAS_MATERIAL ord=1 INSTANCE-src overload is gone.
          pipeline.ObjectHasMaterial(pipeline.InternObject(objectId), matK);
        }
      }
    }

    foreach (var colorProxy in colorPacker.ColorProxies.Values)
    {
      int colorK = pipeline.AddColor(colorProxy.value);
      foreach (var objectId in colorProxy.objects.Distinct())
      {
        if (geometryKsByAppId.TryGetValue(objectId, out var gKs))
        {
          foreach (var gK in gKs)
          {
            pipeline.HasColor(gK, colorK);
          }
        }
        else if (instanceObjectKByAppId.TryGetValue(objectId, out var objK))
        {
          // a placement paints its own colour: no geometry of its own, so it lives on the object plane as
          // OBJECT_HAS_COLOR [bundle-spec rel 27] — the retired HAS_COLOR ord=1 object-src overload is gone.
          pipeline.ObjectHasColor(objK, colorK);
        }
      }
    }
  }

  /// <summary>
  /// Flattens the nested dict into the dotted paths eav.model expects, one row per leaf. Same delimiter as
  /// SpecklePropertyGroupGoo, so the reader nests it straight back.
  /// </summary>
  private static void EmitModelProperties(
    ObjectsArtifactPipeline pipeline,
    ArtefactSessionLog session,
    IReadOnlyDictionary<string, object?> props,
    string? prefix
  )
  {
    foreach (var kv in props)
    {
      string path = prefix is null ? kv.Key : $"{prefix}{Constants.PROPERTY_PATH_DELIMITER}{kv.Key}";
      switch (kv.Value)
      {
        case IReadOnlyDictionary<string, object?> nested:
          EmitModelProperties(pipeline, session, nested, path);
          break;
        // a converted Plane or Vector is the one leaf eav.model can't hold - stringifying it stores a type name
        case Base:
          session.Increment("modelPropertiesSkipped");
          break;
        default:
          pipeline.AddModelProperty(path, kv.Value); // drops nulls and non-finite numerics itself
          break;
      }
    }
  }

  private static readonly Dictionary<string, object?> s_emptyProps = new();

  private static IReadOnlyDictionary<string, object?> PropertiesOf(Base @base) =>
    @base["properties"] is IReadOnlyDictionary<string, object?> props ? props : s_emptyProps;

  // ENG-11940: Load hands an object out as its stored rows - root scalars beside a "properties" group. Written as
  // the property tree again, that whole shape lands under "properties." and nests one level deeper on every loop.
  // Each value goes back to its stored path instead, as a root row: the pipeline writes those keys verbatim, where
  // its property walk would reshape parameter-like groups and Material Quantities a second time.
  private static void AddObjectProperties(
    WalkContext ctx,
    string appId,
    SpeckleWrapper wrapper,
    IReadOnlyDictionary<string, object?> props,
    KeyValuePair<string, object?>[] rootScalars
  )
  {
    bool isStoredShape =
      props.TryGetValue("speckle_type", out var storedType) && storedType is string
      || wrapper.ObjectIndex is not null
        && props.TryGetValue(Constants.PROPERTIES_PROP, out var group)
        && group is IReadOnlyDictionary<string, object?>;
    if (!isStoredShape)
    {
      ctx.Pipeline.AddProperties(appId, props, rootScalars);
      return;
    }

    var rows = new List<KeyValuePair<string, object?>>(rootScalars);
    foreach (var kv in props)
    {
      if (!rootScalars.Any(root => root.Key == kv.Key))
      {
        AddStoredRows(kv.Key, kv.Value, rows);
      }
    }
    ctx.Pipeline.AddProperties(appId, s_emptyProps, rows);
  }

  private static void AddStoredRows(string path, object? value, List<KeyValuePair<string, object?>> rows)
  {
    if (value is IReadOnlyDictionary<string, object?> group)
    {
      foreach (var kv in group)
      {
        AddStoredRows($"{path}.{kv.Key}", kv.Value, rows);
      }
      return;
    }
    rows.Add(new(path, value));
  }

  private static KeyValuePair<string, object?>[] RootScalars(
    string speckleType,
    string? name,
    string units,
    string sourceType
  ) =>
    new KeyValuePair<string, object?>[]
    {
      new("speckle_type", speckleType),
      new("name", name),
      new("units", units),
      new("type", sourceType),
    };

  private static double[] Flatten(Matrix4x4 m) =>
    new[]
    {
      m.M11,
      m.M12,
      m.M13,
      m.M14,
      m.M21,
      m.M22,
      m.M23,
      m.M24,
      m.M31,
      m.M32,
      m.M33,
      m.M34,
      m.M41,
      m.M42,
      m.M43,
      m.M44,
    };

  // Threaded through the recursive walk instead of a field-per-build, so the builder stays reentrant-safe.
  private sealed record WalkContext(
    ObjectsArtifactPipeline Pipeline,
    string Units,
    GrasshopperColorPacker ColorPacker,
    GrasshopperMaterialPacker MaterialPacker,
    GrasshopperBlockPacker BlockPacker,
    Dictionary<string, List<int>> GeometryKsByAppId,
    Dictionary<string, int> InstanceKByAppId,
    // a placement's colour tags on its OBJECT and its material on its INSTANCE node, so both Ks are needed
    Dictionary<string, int> InstanceObjectKByAppId,
    // every placed object (geometry, data object, instance) by applicationId - what a canvas relation can point at
    Dictionary<string, int> ObjectKByAppId,
    // the relations those objects carry, queued with their source K until every target K exists
    List<PendingRelation> PendingRelations,
    List<SendConversionResult> Results,
    ArtefactSessionLog Session,
    IProgress<CardProgress> Progress,
    CancellationToken CancellationToken
  )
  {
    /// <summary>A placed object: relatable from now on, and its own outgoing relations go in the queue.</summary>
    public void RegisterObject(string appId, int objK, SpeckleWrapper wrapper)
    {
      ObjectKByAppId[appId] = objK;
      foreach (var relation in wrapper.Relations)
      {
        PendingRelations.Add(new PendingRelation(appId, objK, wrapper.Name, relation));
      }
    }
  }

  private sealed record PendingRelation(string SourceId, int SourceK, string? SourceName, SpeckleRelation Relation);

  private sealed record BundleResult(
    IReadOnlyDictionary<string, string> Bundle,
    string RootId,
    int ObjectCount,
    IReadOnlyList<SendConversionResult> Results
  );
}
