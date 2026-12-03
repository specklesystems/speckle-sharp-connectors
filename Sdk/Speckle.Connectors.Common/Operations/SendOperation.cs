using GraphQL;
using Speckle.Connectors.Common.Builders;
using Speckle.Connectors.Common.Caching;
using Speckle.Connectors.Common.Conversion;
using Speckle.Connectors.Common.Threading;
using Speckle.Connectors.Logging;
using Speckle.InterfaceGenerator;
using Speckle.Sdk;
using Speckle.Sdk.Api;
using Speckle.Sdk.Api.GraphQL.Inputs;
using Speckle.Sdk.Api.GraphQL.Models;
using Speckle.Sdk.Bundles;
using Speckle.Sdk.Common.Exceptions;
using Speckle.Sdk.Credentials;
using Speckle.Sdk.Helpers;
using Speckle.Sdk.Logging;
using Speckle.Sdk.Models;
using Speckle.Sdk.Pipelines.Progress;
using Speckle.Sdk.Pipelines.Send;
using Speckle.Sdk.Serialisation;
using Speckle.Sdk.Serialisation.V2.Send;
using Version = Speckle.Sdk.Api.GraphQL.Models.Version;
#if !NET8_0_OR_GREATER
using System.Net.Http;
#endif

namespace Speckle.Connectors.Common.Operations;

[GenerateAutoInterface]
public sealed class SendOperation<T>(
  IRootObjectBuilder<T> rootObjectBuilder,
  ISendConversionCache sendConversionCache,
  ISendProgress sendProgress,
  ISendOperationExecutor sendOperationExecutor,
  IThreadContext threadContext,
  ISdkActivityFactory activityFactory,
  ISpeckleApplication speckleApplication,
  IIngestionProgressManagerFactory ingestionProgressManagerFactory,
  ISpeckleHttp speckleHttp,
  ISendPipelineFactory sendPipelineFactory,
  IAssemblyCompatibilityCheck compatabilityCheck,
  IRootContinuousTraversalBuilder<T>? rootContinuousTraversalBuilder = null,
  IArtifactRootObjectBuilder<T>? artifactRootObjectBuilder = null,
  IBundleBuilder<T>? bundleBuilder = null,
  IBundleSender? bundleSender = null
) : ISendOperation<T>
{
  /// <param name="versionMessage">
  /// Only used where we create the version ourselves. The packfile / artefact / bundle rails leave that to the server,
  /// which has no message to work with - those callers must set it once the ingestion completes (ENG-9835).
  /// </param>
  /// <param name="useArtifacts">
  /// Grasshopper-only escape hatch, don't use elsewhere. False skips the 4.0 artefact path and falls through to the
  /// v3 routes below. GH's deprecated Publish components pass false because a saved .gh file outlives the connector
  /// upgrade - an upgraded author shouldn't silently create versions their teammates can't read. Remove this
  /// parameter when those components go.
  /// </param>
  public async Task<(SendOperationResult sendResult, string versionId, string? ingestionId)> Send(
    IReadOnlyList<T> objects,
    SendInfo sendInfo,
    string? fileName,
    long? fileSizeBytes,
    string? versionMessage,
    IProgress<CardProgress> uiProgress,
    bool saveToCache,
    CancellationToken cancellationToken,
    bool useArtifacts = true
  )
  {
    bool useModelIngestionSend = await CheckUseModelIngestionSend(sendInfo);
    if (useModelIngestionSend)
    {
      // Speckle 4.0 artefact path: when a producer (SGEO + eav + envelope parquet) builder is wired (i.e. the
      // connector registers IArtifactRootObjectBuilder<T> — today Revit + Rhino; the SDK producer now builds on
      // netstandard2.0 too, so it runs on the net48 plugins as well as net8), it owns the whole write+upload and
      // creates the version via the v2 endpoints. Takes precedence over the packfile / legacy ingestion paths.
      // useArtifacts is a Grasshopper-only opt-out - see the param docs.
      // Preferred: the connector converts into a BundleBuilder and the SDK ships it (Send3 / IBundleSender).
      if (bundleBuilder != null && bundleSender != null && useArtifacts)
      {
        return await SendViaBundle(objects, sendInfo, fileName, fileSizeBytes, uiProgress, cancellationToken);
      }
      if (artifactRootObjectBuilder != null && useArtifacts)
      {
        return await SendViaArtifacts(objects, sendInfo, fileName, fileSizeBytes, uiProgress, cancellationToken);
      }

      bool usePackfileSend =
        rootContinuousTraversalBuilder != null
        && await CheckPackfileSendEndpoints(sendInfo, cancellationToken)
        && compatabilityCheck.ValidateStjCompatibility();

      if (usePackfileSend)
      {
        return await SendViaPackfile(
          objects,
          sendInfo,
          fileName,
          fileSizeBytes,
          versionMessage,
          uiProgress,
          saveToCache,
          cancellationToken
        );
      }
      return await SendViaIngestion(
        objects,
        sendInfo,
        fileName,
        fileSizeBytes,
        versionMessage,
        uiProgress,
        saveToCache,
        cancellationToken
      );
    }
    else
    {
      return await SendViaVersionCreate(objects, sendInfo, versionMessage, uiProgress, saveToCache, cancellationToken);
    }
  }

  private async Task<(SendOperationResult sendResult, string versionId, string? ingestionId)> SendViaPackfile(
    IReadOnlyList<T> objects,
    SendInfo sendInfo,
    string? fileName,
    long? fileSizeBytes,
    // unused: the server creates the version here, not us - see the param docs on Send
#pragma warning disable IDE0060
    string? versionMessage,
#pragma warning restore IDE0060
    IProgress<CardProgress> uiProgress,
    bool saveToCache,
    CancellationToken cancellationToken
  )
  {
    if (rootContinuousTraversalBuilder == null)
    {
      throw new InvalidOperationException("rootContinuousTraversalBuilder cannot be null");
    }

    ModelIngestion ingestion = await CreateIngestion(sendInfo, fileName, fileSizeBytes, cancellationToken);
    using var ingestionScope = ActivityScope.SetTag("modelIngestion.Id", ingestion.id);

    var ingestionProgress = ingestionProgressManagerFactory.CreateInstance(
      sendInfo.Client,
      ingestion,
      TimeSpan.FromSeconds(10),
      cancellationToken
    );

    AggregateProgress<CardProgress> progress = new(ingestionProgress, uiProgress);
    try
    {
      var sendPipeline = sendPipelineFactory.CreateInstance(
        sendInfo.ProjectId,
        ingestion.id,
        sendInfo.Account,
        new RenderedStreamProgress(progress),
        cancellationToken
      );
      var buildResult = await rootContinuousTraversalBuilder.Build(
        objects,
        sendInfo.ProjectId,
        sendPipeline,
        progress,
        cancellationToken
      );

      buildResult.RootObject["version"] = 3;
      if (saveToCache)
      {
        WriteReferencesToCache(buildResult.ConversionResults, sendInfo.ProjectId);
      }

      SendOperationResult result = new(
        buildResult.RootObject.id!,
        new Dictionary<Id, ObjectReference>(),
        buildResult.ConversionResults
      );

      // NOTE: clients do not need to complete the ingestion - that's going to the be the server's job
      // string createdVersionId = await sendInfo.Client.Ingestion.Complete(
      //   new(ingestion.id, sendInfo.ProjectId, result.RootObjId, versionMessage),
      //   CancellationToken.None
      // );

      return (result, "latest", ingestion.id);
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      _ = await sendInfo.Client.Ingestion.FailWithCancel(
        new(ingestion.id, sendInfo.ProjectId, "User requested cancellation"),
        CancellationToken.None
      );
      throw;
    }
    catch (IngestionValidationException ex)
    {
      _ = await sendInfo.Client.Ingestion.FailWithInvalid(
        new(ingestion.id, sendInfo.ProjectId, ex.Message),
        CancellationToken.None
      );
      throw;
    }
    catch (Exception ex)
    {
      _ = await sendInfo.Client.Ingestion.FailWithError(
        ModelIngestionFailedInput.FromException(ingestion.id, sendInfo.ProjectId, ex),
        CancellationToken.None
      );
      throw;
    }
  }

  /// <summary>
  /// The Speckle 2026.9.0 send: the connector's <see cref="IBundleBuilder{T}"/> converts into a
  /// <see cref="BundleBuilder"/>, then <see cref="IBundleSender"/> creates the ingestion (server pre-allocated
  /// version id), finishes the bundle under that id, uploads it over the v2 artifacts rail and reports failure or
  /// cancellation to the server. The version's <c>referencedObject</c> is the bundle reference.
  /// </summary>
  private async Task<(SendOperationResult sendResult, string versionId, string? ingestionId)> SendViaBundle(
    IReadOnlyList<T> objects,
    SendInfo sendInfo,
    string? fileName,
    long? fileSizeBytes,
    IProgress<CardProgress> uiProgress,
    CancellationToken cancellationToken
  )
  {
    BundleBuild built = await bundleBuilder!.Build(objects, sendInfo.ProjectId, uiProgress, cancellationToken);
    using BundleBuilder bundle = built.Bundle;

    // Finish + upload on a worker thread: the parquet finalize is sync-over-async and deadlocks on a UI dispatcher.
    uiProgress.Report(new("Uploading...", null));
    SendResult sent = await threadContext.RunOnWorkerAsync(() =>
      bundleSender!.SendAsync(
        sendInfo.Account,
        sendInfo.ProjectId,
        sendInfo.ModelId,
        bundle,
        new SendOptions(FileName: fileName, FileSizeBytes: fileSizeBytes),
        cancellationToken
      )
    );

    // The version exists once the server finishes ingesting; the ingestion id is what the DUI subscribes on.
    return (
      new SendOperationResult(sent.BundleReference, new Dictionary<Id, ObjectReference>(), built.ConversionResults),
      sent.VersionId,
      sent.IngestionId
    );
  }

  private async Task<(SendOperationResult sendResult, string versionId, string? ingestionId)> SendViaArtifacts(
    IReadOnlyList<T> objects,
    SendInfo sendInfo,
    string? fileName,
    long? fileSizeBytes,
    IProgress<CardProgress> uiProgress,
    CancellationToken cancellationToken
  )
  {
    if (artifactRootObjectBuilder == null)
    {
      throw new InvalidOperationException("artifactRootObjectBuilder cannot be null");
    }

    ModelIngestion ingestion = await CreateIngestion(sendInfo, fileName, fileSizeBytes, cancellationToken);
    using var ingestionScope = ActivityScope.SetTag("modelIngestion.Id", ingestion.id);

    // The artefact pipeline bakes the version id into the artefact filenames and uses it as the commit PK
    // at complete — so it MUST be pre-allocated at ingestion creation. Older servers that only mint the id
    // at complete time don't support this path.
    if (string.IsNullOrEmpty(ingestion.versionId))
    {
      throw new InvalidOperationException(
        "The server did not pre-allocate a version id for this ingestion; the Speckle 4.0 artefact upload path requires a server that supports the v2 data endpoints."
      );
    }

    var ingestionProgress = ingestionProgressManagerFactory.CreateInstance(
      sendInfo.Client,
      ingestion,
      TimeSpan.FromSeconds(5),
      cancellationToken
    );
    AggregateProgress<CardProgress> progress = new(ingestionProgress, uiProgress);
    try
    {
      ArtifactBuildResult buildResult = await artifactRootObjectBuilder.BuildAndUpload(
        objects,
        sendInfo.ProjectId,
        ingestion.id,
        ingestion.versionId!,
        sendInfo.Account,
        progress,
        cancellationToken
      );

      SendOperationResult result = new(
        buildResult.RootId,
        new Dictionary<Id, ObjectReference>(),
        buildResult.ConversionResults
      );

      // The pipeline's `complete` only signals "upload done" — the server creates the version after datgen.
      // Returning the ingestion id makes the DUI subscribe and show "version created" only when it truly exists.
      return (result, buildResult.VersionId, ingestion.id);
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      _ = await sendInfo.Client.Ingestion.FailWithCancel(
        new(ingestion.id, sendInfo.ProjectId, "User requested cancellation"),
        CancellationToken.None
      );
      throw;
    }
    catch (Exception ex)
    {
      _ = await sendInfo.Client.Ingestion.FailWithError(
        ModelIngestionFailedInput.FromException(ingestion.id, sendInfo.ProjectId, ex),
        CancellationToken.None
      );
      throw;
    }
  }

  private async Task<(SendOperationResult sendResult, string versionId, string? ingestionId)> SendViaIngestion(
    IReadOnlyList<T> objects,
    SendInfo sendInfo,
    string? fileName,
    long? fileSizeBytes,
    string? versionMessage,
    IProgress<CardProgress> uiProgress,
    bool saveToCache,
    CancellationToken cancellationToken
  )
  {
    if (!await HasCompleteWithVersion(sendInfo, cancellationToken))
    {
      throw new LegacySendUnavailableException();
    }
    ModelIngestion ingestion = await CreateIngestion(sendInfo, fileName, fileSizeBytes, cancellationToken);
    using var ingestionScope = ActivityScope.SetTag("modelIngestionId", ingestion.id);

    var ingestionProgress = ingestionProgressManagerFactory.CreateInstance(
      sendInfo.Client,
      ingestion,
      TimeSpan.FromSeconds(5),
      cancellationToken
    );
    AggregateProgress<CardProgress> progress = new(ingestionProgress, uiProgress);
    try
    {
      SendOperationResult result = await ConvertAndSend(objects, sendInfo, progress, saveToCache, cancellationToken);

      // NOTE: Ingestion.Complete is obsolete (ENG-9221) - completeWithVersion bypasses the v2 REST uploads/complete
      // seam, so the version it creates is not viewer-consumable in the bundle era. This is the legacy fallback path,
      // only reached when the connector has neither an artefact builder nor packfile endpoints, so it keeps using it.
      // ENG-9264 tracks migrating this path to the v2 REST flow (or deleting it) and dropping the suppression.
#pragma warning disable CS0618
      string createdVersionId = await sendInfo.Client.Ingestion.Complete(
        new(ingestion.id, sendInfo.ProjectId, result.RootObjId, versionMessage),
        CancellationToken.None
      );
#pragma warning restore CS0618

      // NOTE: it might seem weird to pass null for ingestion.id 'null' here but there is a reason.
      // Because we complete ingestion here in .NET which is safe to pass null ingestion id that we don't want DUI explicitly subscribe to ingestion changes.
      // I am hoping we will get rid of from logical branching once we have model ingestion on public server
      return (result, createdVersionId, null);
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      _ = await sendInfo.Client.Ingestion.FailWithCancel(
        new(ingestion.id, sendInfo.ProjectId, "User requested cancellation"),
        CancellationToken.None
      );
      throw;
    }
    catch (Exception ex)
    {
      _ = await sendInfo.Client.Ingestion.FailWithError(
        ModelIngestionFailedInput.FromException(ingestion.id, sendInfo.ProjectId, ex),
        CancellationToken.None
      );
      throw;
    }
  }

  private async Task<(SendOperationResult sendResult, string versionId, string? ingestionId)> SendViaVersionCreate(
    IReadOnlyList<T> objects,
    SendInfo sendInfo,
    string? versionMessage,
    IProgress<CardProgress> progress,
    bool saveToCache,
    CancellationToken cancellationToken
  )
  {
    SendOperationResult result = await ConvertAndSend(objects, sendInfo, progress, saveToCache, cancellationToken);

    // This is the deliberate legacy rail for connectors without an IBundleBuilder; migration off it is per-connector.
#pragma warning disable CS0618 // Type or member is obsolete
    Version version = await sendInfo.Client.Version.Create(
      new(
        result.RootObjId,
        sendInfo.ModelId,
        sendInfo.ProjectId,
        sourceApplication: speckleApplication.Slug,
        message: versionMessage
      ),
      cancellationToken
    );
#pragma warning restore CS0618 // Type or member is obsolete
    return (result, version.id, null);
  }

  public async Task<SendOperationResult> ConvertAndSend(
    IReadOnlyList<T> objects,
    SendInfo sendInfo,
    IProgress<CardProgress> onOperationProgressed,
    bool saveToCache,
    CancellationToken cancellationToken
  )
  {
    var buildResult = await Build(objects, sendInfo.ProjectId, onOperationProgressed, cancellationToken);
    // base object handler is separated, so we can do some testing on non-production databases
    // exact interface may want to be tweaked when we implement this
    var results = await threadContext.RunOnWorkerAsync(async () =>
    {
      SerializeProcessResults results = await SendObjects(
        buildResult.RootObject,
        sendInfo.ProjectId,
        sendInfo.Account,
        onOperationProgressed,
        saveToCache,
        cancellationToken
      );

      return results;
    });
    return new(results.RootId, results.ConvertedReferences, buildResult.ConversionResults);
  }

  public async Task<RootObjectBuilderResult> Build(
    IReadOnlyList<T> objects,
    string projectId,
    IProgress<CardProgress> onOperationProgressed,
    CancellationToken cancellationToken
  )
  {
    var buildResult = await rootObjectBuilder.Build(objects, projectId, onOperationProgressed, cancellationToken);
    // POC: Jonathon asks on behalf of willow twin - let's explore how this can work
    // buildResult.RootObject["@report"] = new Report { ConversionResults = buildResult.ConversionResults };
    buildResult.RootObject["version"] = 3;
    return buildResult;
  }

  public async Task<SerializeProcessResults> SendObjects(
    Base commitObject,
    string projectId,
    Account account,
    IProgress<CardProgress> onOperationProgressed,
    bool saveToCache,
    CancellationToken cancellationToken
  )
  {
    cancellationToken.ThrowIfCancellationRequested();

    onOperationProgressed.Report(new("Uploading...", null));
    using var activity = activityFactory.Start("SendOperation");

    sendProgress.Begin();
    var sendResult = await sendOperationExecutor.Send(
      new Uri(account.serverInfo.url),
      projectId,
      account.token,
      commitObject,
      onProgressAction: new PassthroughProgress(args => sendProgress.Report(onOperationProgressed, args)),
      cancellationToken
    );

    if (saveToCache)
    {
      sendConversionCache.StoreSendResult(projectId, sendResult.ConvertedReferences);
    }

    cancellationToken.ThrowIfCancellationRequested();

    return sendResult;
  }

  /// <summary>
  /// There are three paths for this function:
  /// <ul>
  /// <li>Server Supports ingestion, and the user has permission to create an ingetsion => returns <see langword="true"/></li>
  /// <li> Server doesn't support ingestions (i.e. public server or old servers) => returns <see langword="false"/></li>
  /// <li> Server Supports ingestions, but the user doesn't have permission to create ingestion => throws <see cref="WorkspacePermissionException"/></li>
  /// </ul>
  /// </summary>
  /// <param name="sendInfo"></param>
  private async Task<ModelIngestion> CreateIngestion(
    SendInfo sendInfo,
    string? fileName,
    long? fileSizeBytes,
    CancellationToken cancellationToken
  )
  {
    ModelIngestionCreateInput input = new(
      sendInfo.ModelId,
      sendInfo.ProjectId,
      $"Sending from {speckleApplication.ApplicationAndVersion}",
      new(
        speckleApplication.Slug,
        speckleApplication.HostApplicationVersion,
        fileName,
        fileSizeBytes,
        connectorVersion: speckleApplication.SpeckleVersion
      ),
      600
    );
    try
    {
      return await sendInfo.Client.Ingestion.Create(input, cancellationToken);
    }
    catch (AggregateException ex) when (ex.InnerExceptions.OfType<SpeckleGraphQLBadInputException>().Any())
    {
      // Servers before 2026.9.8 reject SourceDataInput.connectorVersion as bad input. Any bad-input error is
      // retried without it rather than matching the message: the SDK omits a null from the request, so the retry
      // sends exactly what 2026.9.0 connectors sent, and a genuinely bad input just fails the same way again (ENG-10524).
      return await sendInfo.Client.Ingestion.Create(
        input with
        {
          sourceData = input.sourceData with { connectorVersion = null },
        },
        cancellationToken
      );
    }
  }

  private sealed record SchemaField(string Name);

  private sealed record SchemaType(List<SchemaField>? Fields);

  private sealed record SchemaTypeResponse(SchemaType? Data);

  /// <summary>
  /// Asks the server's schema whether the mutation this rail ends on still exists, before anything is converted or
  /// uploaded: a server without it (next) fails the upload with a bare 404, which says nothing about the cause
  /// [ENG-11693].
  /// </summary>
  /// <returns><see langword="false"/> only when the schema lists the ingestion mutations without it; a server that does not answer the question counts as having it</returns>
  private static async Task<bool> HasCompleteWithVersion(SendInfo sendInfo, CancellationToken cancellationToken)
  {
    //language=graphql
    const string QUERY = """
      query IngestionMutations {
        data: __type(name: "ProjectModelIngestionMutations") {
          fields(includeDeprecated: true) {
            name
          }
        }
      }
      """;
    try
    {
      var response = await sendInfo.Client.ExecuteGraphQLRequest<SchemaTypeResponse>(
        new GraphQLRequest { Query = QUERY },
        cancellationToken
      );
      return response.Data?.Fields is not { } fields || fields.Any(f => f.Name == "completeWithVersion");
    }
    catch (Exception ex) when (!ex.IsFatal() && !cancellationToken.IsCancellationRequested)
    {
      return true;
    }
  }

  /// <returns><see langword="true"/> if we should use model ingestion based send functions, false</returns>
  /// <exception cref="WorkspacePermissionException">Thrown if the server supports model ingestion, but for other reasons we won't beable to create an ingestion</exception>
  private static async Task<bool> CheckUseModelIngestionSend(SendInfo sendInfo)
  {
    bool useModelIngestionSend = true;
    try
    {
      PermissionCheckResult permissionCheck = await sendInfo.Client.Model.CanCreateModelIngestion(
        sendInfo.ProjectId,
        sendInfo.ModelId
      );
      permissionCheck.EnsureAuthorised();
    }
    catch (AggregateException ex) when (ex.InnerExceptions.OfType<SpeckleGraphQLInvalidQueryException>().Any())
    {
      // CanCreateModelIngestion will throw this if the server is too old and doesn't support model ingestion API
      useModelIngestionSend = false;
    }

    return useModelIngestionSend;
  }

  /// <param name="sendInfo"></param>
  /// <param name="cancellationToken"></param>
  /// <exception cref="FormatException">server returned a response, but it was neither <c>true</c> nor <c>false</c> (case insensitive)</exception>
  /// <exception cref="HttpRequestException ">Request failed, or the server returned a non-successful status code that wasn't <c>404</c></exception>
  /// <returns>
  /// Returns <see langword="true"/> if the server supports the new packfile data uploads,
  /// <see langword="false"/> if the server doesn't explicitly, or implicitly via a <c>404</c> response.
  /// Will throw for unexpected cases.
  /// </returns>
  private async Task<bool> CheckPackfileSendEndpoints(SendInfo sendInfo, CancellationToken cancellationToken)
  {
    Uri url = new Uri(new Uri(sendInfo.Account.serverInfo.url), "/api/v1/data-module-enabled");
    using HttpClient client = speckleHttp.CreateHttpClient();
    using var response = await client.GetAsync(url, cancellationToken);
    if (response.StatusCode != System.Net.HttpStatusCode.NotFound)
    {
      response.EnsureSuccessStatusCode();
#if NET8_0_OR_GREATER
      string responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
#else
      string responseBody = await response.Content.ReadAsStringAsync();
#endif
      return bool.Parse(responseBody);
    }

    return false;
  }

  /// <summary>
  /// Reads the conversion results and any <see cref="ObjectReference"/> will be written to cache.
  /// All other values will be ignored.
  /// </summary>
  /// <remarks>
  /// For the connectors that support send caching, we are reporting all results as either  <see cref="ObjectReference"/> or <see langword="null"/>
  /// For Navisworks, which we no longer support send caching, it reports other <see cref="Base"/> subtypes, and those will not be cached.
  /// </remarks>
  /// <param name="conversionResults"></param>
  /// <param name="projectId"></param>
  private void WriteReferencesToCache(IReadOnlyList<SendConversionResult> conversionResults, string projectId)
  {
    // We write the objects to the cache after they've been uploaded to the server
    // There is still an inbuilt "bad" assumption here that, successfully uploading NDJson means the server is able to re-materialize ids -
    // but this is only true once the `Version` object is created
    // Since for many reasons, the server could fail to process the json...
    // This would leave this send cache out-of-sync with the server, and lead to failed processing of subsequent NDJson uploads
    // For now, we've taken the decision that it's unlikely to happen...

    var references = new Dictionary<Id, ObjectReference>();
    foreach (var x in conversionResults)
    {
      if (x.Result is ObjectReference r)
      {
        // NOTE: why not ToDictionary -> we might end up reoccurring object references for any reason. instancing, linked models etc.
        // ToDictionary throws 'item already exists' errors. but safe to override items in references dictionary since they are unique
        references[new Id(x.SourceId)] = r;
      }
    }
    sendConversionCache.StoreSendResult(projectId, references);
  }
}

public record SendOperationResult(
  string RootObjId,
  IReadOnlyDictionary<Id, ObjectReference> ConvertedReferences,
  IReadOnlyList<SendConversionResult> ConversionResults
);
