using System.Diagnostics;
using GraphQL;
using Microsoft.Extensions.DependencyInjection;
using Speckle.Connectors.Common.Extensions;
using Speckle.Connectors.Common.Operations;
using Speckle.Connectors.GrasshopperShared.HostApp;
using Speckle.Connectors.GrasshopperShared.Registration;
using Speckle.Sdk;
using Speckle.Sdk.Api;
using Speckle.Sdk.Api.GraphQL.Inputs;
using Speckle.Sdk.Api.GraphQL.Models;
using Speckle.Sdk.Api.GraphQL.Models.Responses;
using Speckle.Sdk.Credentials;
using Version = Speckle.Sdk.Api.GraphQL.Models.Version;

namespace Speckle.Connectors.GrasshopperShared.Components.Operations.Wizard;

/// <summary>
/// Wizard to handle cascading selections in an order Workspace, Project, Model and Version for operations.
/// Wraps the UI components with it and exposes the state of the selection to consumer.
/// </summary>
public class SpeckleOperationWizard
{
  private readonly IClientFactory _clientFactory;

  public Account? SelectedAccount { get; private set; }
  public List<Account>? Accounts { get; }
  public LimitedWorkspace? SelectedWorkspace { get; private set; }
  public Project? SelectedProject { get; private set; }
  public Model? SelectedModel { get; private set; }
  public Version? SelectedVersion { get; private set; }
  public bool IsLatestVersion { get; private set; }

  public WorkspaceMenuHandler WorkspaceMenuHandler { get; }
  public ProjectMenuHandler ProjectMenuHandler { get; }
  public ModelMenuHandler ModelMenuHandler { get; }
  public VersionMenuHandler? VersionMenuHandler { get; }

  private readonly Func<Task> _refreshComponent;
  private readonly Func<string, Task> _updateComponentMessage;
  private readonly IAccountService _accountService;
  private readonly IAccountManager _accountManager;

  /// <param name="refreshComponent"> Callback function to trigger when component need to refresh itself.</param>
  /// <param name="isSender"> Whether it will be used in sender or receiver. Accordingly, the wizard will manage versions or not.</param>
  public SpeckleOperationWizard(Func<Task> refreshComponent, Func<string, Task> updateComponentMessage, bool isSender)
  {
    _refreshComponent = refreshComponent;
    _updateComponentMessage = updateComponentMessage;
    _clientFactory = PriorityLoader.Container.GetRequiredService<IClientFactory>();
    _accountManager = PriorityLoader.Container.GetRequiredService<IAccountManager>();
    _accountService = PriorityLoader.Container.GetRequiredService<IAccountService>();

    var userSelectedAccountId = _accountService.GetUserSelectedAccountId();
    Accounts = _accountManager.GetAccounts().ToList();
    SelectedAccount = Accounts.FirstOrDefault(a => a.id == userSelectedAccountId);

    WorkspaceMenuHandler = new WorkspaceMenuHandler(FetchWorkspaces, CreateNewWorkspace);
    ProjectMenuHandler = new ProjectMenuHandler(FetchProjects);
    // The one model selector feeds Publish and Load alike, so it cannot tell which it is picking for [ENG-12030].
    ModelMenuHandler = new ModelMenuHandler(FetchModels, CreateModel, CanCreateModel);
    if (!isSender)
    {
      VersionMenuHandler = new VersionMenuHandler(FetchVersions);
      VersionMenuHandler.VersionSelected += OnVersionSelected;
    }

    WorkspaceMenuHandler.WorkspaceSelected += OnWorkspaceSelected;
    ProjectMenuHandler.ProjectSelected += OnProjectSelected;
    ModelMenuHandler.ModelSelected += OnModelSelected;
  }

  public (SpeckleUrlModelResource, PermissionCheckResult) SolveInstanceWithUrlInput(
    string input,
    bool isSender,
    string? token
  )
  {
    // When input is provided, lock interaction of buttons so only text is shown (no context menu)
    // Should perform validation, fill in all internal data of the component (project, model, version, account)
    // Should notify user if any of this goes wrong.

    var resources = SpeckleResourceBuilder.FromUrlString(input, token);
    if (resources.Length == 0)
    {
      throw new SpeckleException("Input url string was empty");
    }

    if (resources.Length > 1)
    {
      throw new SpeckleException("Input multi-model url is not supported");
    }

    var resource = resources.First();
    using var scope = PriorityLoader.CreateScopeForActiveDocument();
    var urlDerivedAccount = resource.Account.GetAccount(scope);

    // if no account is selected, happily go through the url derived account approach
    if (SelectedAccount == null)
    {
      SetAccount(urlDerivedAccount, false);
    }
    // if we have an account from right-click context-menu, we rely on that and just validate that it's actually applicable to that server
    else if (urlDerivedAccount != null && SelectedAccount.serverInfo.url != urlDerivedAccount.serverInfo.url)
    {
      throw new SpeckleException(
        $"Selected account is for '{SelectedAccount.serverInfo.url}' "
          + $"but URL requires '{urlDerivedAccount.serverInfo.url}'"
      );
    }

    // we have both scenarios covered
    // Scenario #1 - default account from url
    // Scenario #2 - triggered by account switch on right-click context (and validated)
    if (SelectedAccount == null)
    {
      throw new SpeckleException(
        $"No appropriate account found for the given '{urlDerivedAccount?.serverInfo.url}' server"
      );
    }
    using var userScope = UserActivityScope.AddUserScope(SelectedAccount);
    IClient client = _clientFactory.Create(SelectedAccount);

    var project = RunSync(() => client.Project.Get(resource.ProjectId));
    var projectPermissions = RunSync(() => client.Project.GetPermissions(resource.ProjectId));
    if (project != null && project.workspaceId != null)
    {
      var workspace = RunSync(() => client.Workspace.Get(project.workspaceId));
      WorkspaceMenuHandler.RedrawMenuButton(workspace);
    }

    ProjectMenuHandler.RedrawMenuButton(project);

    ModelPermissionChecks modelPermissions;
    switch (resource)
    {
      case SpeckleUrlLatestModelVersionResource r:
        var model = RunSync(() => client.Model.Get(r.ModelId, r.ProjectId));
        modelPermissions = RunSync(() => client.Model.GetPermissions(r.ProjectId, r.ModelId));
        ModelMenuHandler.RedrawMenuButton(model);
        break;
      case SpeckleUrlModelVersionResource r:
        var m = RunSync(() => client.Model.Get(r.ModelId, r.ProjectId));
        ModelMenuHandler.RedrawMenuButton(m);
        modelPermissions = RunSync(() => client.Model.GetPermissions(r.ProjectId, r.ModelId));
        // TODO: this wont be the case when we have separation between send and receive components
        var v = RunSync(() => client.Version.Get(r.VersionId, r.ProjectId));
        VersionMenuHandler?.RedrawMenuButton(v, false);
        break;
      case SpeckleUrlModelObjectResource:
        throw new SpeckleException("Object URLs are not supported");
      default:
        throw new SpeckleException("Unknown Speckle resource type");
    }

    return (resource, isSender ? modelPermissions.canCreateVersion : projectPermissions.canLoad);
  }

  public void SetAccount(Account? account, bool refreshComponent = true)
  {
    _updateComponentMessage.Invoke("");
    SelectedAccount = account;

    ResetWorkspaces();
    ResetProjects();
    ResetModels();
    ResetVersions();
    if (refreshComponent)
    {
      _refreshComponent.Invoke();
    }
    if (account != null)
    {
      _accountService.SetUserSelectedAccountId(account.id);
    }
  }

  public void SetAccountFromId(string accountId)
  {
    var account = _accountManager.GetAccount(accountId);
    SetAccount(account, false);
  }

#pragma warning disable CA1054
  public void SetAccountFromIdAndUrl(string accountId, string uri)
#pragma warning restore CA1054
  {
    var account = _accountService.GetAccountWithServerUrlFallback(accountId, new Uri(uri));
    SetAccount(account, false);
  }

  public void SetComponentButtonsState(bool enabled)
  {
    WorkspaceMenuHandler.WorkspaceContextMenuButton.Enabled = enabled;
    ProjectMenuHandler.ProjectContextMenuButton.Enabled = enabled;
    ModelMenuHandler.ModelContextMenuButton.Enabled = enabled;
    if (VersionMenuHandler?.VersionContextMenuButton != null)
    {
      VersionMenuHandler.VersionContextMenuButton.Enabled = enabled;
    }
  }

  public void CreateNewWorkspaceUIState()
  {
    WorkspaceMenuHandler.WorkspaceContextMenuButton.Enabled = true;
    WorkspaceMenuHandler.WorkspaceContextMenuButton.Name = "Create New Workspace";
    ProjectMenuHandler.ProjectContextMenuButton.Enabled = false;
    ModelMenuHandler.ModelContextMenuButton.Enabled = false;
    if (VersionMenuHandler?.VersionContextMenuButton != null)
    {
      VersionMenuHandler.VersionContextMenuButton.Enabled = false;
    }
  }

  public void ResetHandlers()
  {
    WorkspaceMenuHandler.Reset();
    ProjectMenuHandler.Reset();
    ModelMenuHandler.Reset();
    VersionMenuHandler?.Reset();
  }

  public void SetWorkspaceFromSavedIdSync(string workspaceId)
  {
    if (SelectedAccount == null)
    {
      return;
    }
    using IClient client = _clientFactory.Create(SelectedAccount);
    var workspace = RunSync(() => client.Workspace.Get(workspaceId));
    SelectedWorkspace = workspace;
    WorkspaceMenuHandler.RedrawMenuButton(SelectedWorkspace);
  }

  public void SetProjectFromSavedIdSync(string projectId)
  {
    if (SelectedAccount == null)
    {
      return;
    }
    using IClient client = _clientFactory.Create(SelectedAccount);
    var project = RunSync(() => client.Project.Get(projectId));
    SelectedProject = project;
    ProjectMenuHandler.RedrawMenuButton(SelectedProject);
  }

  public void SetModelFromSavedIdSync(string modelId)
  {
    if (SelectedAccount == null || SelectedProject == null)
    {
      return;
    }

    using IClient client = _clientFactory.Create(SelectedAccount);
    var model = RunSync(() => client.Model.Get(modelId, SelectedProject.id));
    SelectedModel = model;
    ModelMenuHandler.RedrawMenuButton(SelectedModel);
  }

  public void SetVersionFromSavedIdSync(string versionId)
  {
    if (SelectedAccount == null || SelectedProject == null || SelectedModel == null)
    {
      return;
    }

    using IClient client = _clientFactory.Create(SelectedAccount);
    var version = RunSync(() => client.Version.Get(versionId, SelectedProject.id));
    SelectedVersion = version;
    VersionMenuHandler?.RedrawMenuButton(SelectedVersion, IsLatestVersion);
  }

  /// <summary>
  /// Callback function to retrieve workspaces with the search text
  /// </summary>
  public async Task<ResourceCollection<Workspace>?> FetchWorkspaces(string searchText)
  {
    if (SelectedAccount == null)
    {
      return new ResourceCollection<Workspace>()
      {
        items = new(),
        cursor = null,
        totalCount = 0,
      };
    }

    using IClient client = _clientFactory.Create(SelectedAccount);
    if (!await client.Server.IsWorkspaceEnabled())
    {
      return null;
    }

    var workspaces = await client.ActiveUser.GetWorkspaces(10, null, new UserWorkspacesFilter(searchText));
    WorkspaceMenuHandler.Workspaces = workspaces;
    return workspaces;
  }

  /// <summary>
  /// Callback function to retrieve workspaces with the search text sync
  /// </summary>
  public ResourceCollection<Workspace>? FetchWorkspacesSync(string searchText)
  {
    return Task.Run(async () => await FetchWorkspaces(searchText)).GetAwaiter().GetResult();
  }

  /// <summary>
  /// Callback function to retrieve projects with the search text
  /// </summary>
  public async Task<ResourceCollection<ProjectWithPermissions>> FetchProjects(string searchText)
  {
    if (SelectedAccount == null)
    {
      return new ResourceCollection<ProjectWithPermissions>()
      {
        items = new(),
        cursor = null,
        totalCount = 0,
      };
    }

    using IClient client = _clientFactory.Create(SelectedAccount);
    var workspaceId = SelectedWorkspace?.id ?? null;
    var projects = await client.ActiveUser.GetProjectsWithPermissions(
      10,
      null,
      new UserProjectsFilter(
        searchText,
        workspaceId: workspaceId,
        includeImplicitAccess: true,
        // Left out unless set: a server without personal projects rejects the field [ENG-11693]
        personalOnly: WorkspaceMenuHandler.IsPersonalProjects ? true : null
      )
    );
    ProjectMenuHandler.Projects = projects;
    return projects;
  }

  /// <summary>
  /// Callback function to retrieve projects with the search text sync
  /// </summary>
  public ResourceCollection<ProjectWithPermissions> FetchProjectsSync(string searchText)
  {
    return Task.Run(async () => await FetchProjects(searchText)).GetAwaiter().GetResult();
  }

  /// <summary>
  /// Callback function to retrieve models with the search text
  /// </summary>
  public async Task<ResourceCollection<Model>> FetchModels(string searchText)
  {
    if (SelectedAccount == null || SelectedProject == null)
    {
      return new ResourceCollection<Model>()
      {
        items = new(),
        cursor = null,
        totalCount = 0,
      };
    }

    using IClient client = _clientFactory.Create(SelectedAccount);
    var projectWithModels = await client
      .Project.GetWithModels(SelectedProject.id, 10, modelsFilter: new ProjectModelsFilter(search: searchText))
      .ConfigureAwait(true);
    ModelMenuHandler.Models = projectWithModels.models;
    return projectWithModels.models;
  }

  private sealed record CreatedModel(string Id);

  private sealed record CreatedDocument(List<CreatedModel>? Models);

  private (string projectId, bool allowed)? _canCreateModel;

  /// <summary>Whether the user may create a model in the selected project; a server that cannot say counts as yes.</summary>
  public async Task<bool> CanCreateModel()
  {
    if (SelectedAccount == null || SelectedProject == null)
    {
      return false;
    }
    var projectId = SelectedProject.id;
    if (_canCreateModel?.projectId == projectId)
    {
      return _canCreateModel.Value.allowed;
    }
    bool allowed;
    try
    {
      using IClient client = _clientFactory.Create(SelectedAccount);
      allowed = (await client.Project.GetPermissions(projectId).ConfigureAwait(true)).canCreateModel.authorized;
    }
    catch (Exception ex) when (!ex.IsFatal())
    {
      allowed = true;
    }
    _canCreateModel = (projectId, allowed);
    return allowed;
  }

  /// <summary>
  /// Creates an empty model in the selected project. A server with documents (next) only takes
  /// <c>documents.createModel</c>; the others only <c>modelMutations.create</c> [ENG-12030].
  /// </summary>
  public async Task<Model> CreateModel(string name)
  {
    if (SelectedAccount == null || SelectedProject == null)
    {
      throw new SpeckleException("Select a project first");
    }
    var projectId = SelectedProject.id;
    using IClient client = _clientFactory.Create(SelectedAccount);
    string modelId;
    try
    {
      //language=graphql
      const string QUERY = """
        mutation CreateModelDocument($input: DocumentCreateModelInput!) {
          data: projectMutations {
            data: documents {
              data: createModel(input: $input) {
                models {
                  id
                }
              }
            }
          }
        }
        """;
      var response = await client
        .ExecuteGraphQLRequest<RequiredResponse<RequiredResponse<RequiredResponse<CreatedDocument>>>>(
          new GraphQLRequest { Query = QUERY, Variables = new { input = new { projectId, name } } }
        )
        .ConfigureAwait(true);
      modelId =
        response.data.data.data.Models?.FirstOrDefault()?.Id
        ?? throw new SpeckleException("The server created the model but did not return it");
    }
    catch (Exception ex) when (IsInvalidQuery(ex))
    {
      modelId = (await client.Model.Create(new CreateModelInput(name, null, projectId)).ConfigureAwait(true)).id;
    }
    return await client.Model.Get(modelId, projectId).ConfigureAwait(true);
  }

  private static bool IsInvalidQuery(Exception ex) =>
    ex is SpeckleGraphQLInvalidQueryException
    || ex is AggregateException aggregate
      && aggregate.InnerExceptions.OfType<SpeckleGraphQLInvalidQueryException>().Any();

  /// <summary>
  /// Callback function to retrieve models with the search text sync
  /// </summary>
  public ResourceCollection<Model> FetchModelsSync(string searchText)
  {
    return Task.Run(async () => await FetchModels(searchText)).GetAwaiter().GetResult();
  }

  /// <summary>
  /// Callback function to retrieve amount of versions
  /// </summary>
  public async Task<ResourceCollection<Version>> FetchVersions(int versionCount)
  {
    if (SelectedAccount == null || SelectedProject == null || SelectedModel == null)
    {
      return new ResourceCollection<Version>()
      {
        items = new(),
        cursor = null,
        totalCount = 0,
      };
    }

    using IClient client = _clientFactory.Create(SelectedAccount);
    var newVersionsResult = await client
      .Model.GetWithVersions(SelectedModel.id, SelectedProject.id, versionCount)
      .ConfigureAwait(true);
    if (VersionMenuHandler != null)
    {
      VersionMenuHandler.Versions = newVersionsResult.versions;
    }

    return newVersionsResult.versions;
  }

  /// <summary>
  /// Callback function to retrieve amount of versions
  /// </summary>
  public ResourceCollection<Version> FetchVersionsSync(int versionCount)
  {
    return Task.Run(async () => await FetchVersions(versionCount)).GetAwaiter().GetResult();
  }

  // It is important we never do a `.Result` from within a `SolveInstance` as this WILL cause deadlocking.
  // You have to be careful here, because it will work for some rhino versions,
  // particularly with Rhino9 we're seeing it's not safe.
  // This function forces async work to run on a worker thread, such that the main thread never yields or awaits synchronisation.
  private static T RunSync<T>(Func<Task<T>> work) => Task.Run(work).GetAwaiter().GetResult();

  public void SetDefaultWorkspaceSync()
  {
    if (SelectedAccount == null)
    {
      return;
    }

    using IClient client = _clientFactory.Create(SelectedAccount);
    var activeWorkspace = RunSync(() => client.ActiveUser.GetActiveWorkspace());

    LimitedWorkspace? selectedWorkspace =
      SelectedWorkspace
      ?? activeWorkspace
      ?? (WorkspaceMenuHandler.Workspaces?.items.Count > 0 ? WorkspaceMenuHandler.Workspaces?.items[0] : null);

    SelectedWorkspace = selectedWorkspace;

    WorkspaceMenuHandler.RedrawMenuButton(SelectedWorkspace);
  }

  private void OnWorkspaceSelected(object? sender, WorkspaceSelectedEventArgs e)
  {
    SelectedWorkspace = e.SelectedWorkspace;
    ResetProjects();
    _refreshComponent.Invoke();
  }

  private void OnProjectSelected(object? sender, ProjectSelectedEventArgs e)
  {
    SelectedProject = e.SelectedProject;
    ResetModels();
    _refreshComponent.Invoke();
  }

  private void OnModelSelected(object? sender, ModelSelectedEventArgs e)
  {
    SelectedModel = e.SelectedModel;
    ResetVersions(true);
    _refreshComponent.Invoke();
  }

  private void OnVersionSelected(object? sender, VersionSelectedEventArgs e)
  {
    SelectedVersion = e.SelectedVersion;
    IsLatestVersion = e.IsLatest;
    _refreshComponent.Invoke();
  }

  private void ResetWorkspaces()
  {
    SelectedWorkspace = null;
    WorkspaceMenuHandler.Reset();
    ResetProjects();
  }

  private void ResetProjects()
  {
    SelectedProject = null;
    ProjectMenuHandler.Reset();
    ResetModels();
  }

  private void ResetModels()
  {
    SelectedModel = null;
    ModelMenuHandler.Reset();
    ResetVersions();
  }

  private void ResetVersions(bool defaultToLatest = false)
  {
    SelectedVersion = null;
    VersionMenuHandler?.Reset(defaultToLatest);
  }

  private Task CreateNewWorkspace()
  {
    Process.Start(
      new ProcessStartInfo
      {
        FileName = SelectedAccount?.serverInfo.url + "/workspaces/actions/create",
        UseShellExecute = true,
      }
    );
    return Task.CompletedTask;
  }
}
