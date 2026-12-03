using Speckle.Sdk;
using Speckle.Sdk.Api.GraphQL.Models;

namespace Speckle.Connectors.GrasshopperShared.Components.Operations.Wizard;

public class ModelSelectedEventArgs(Model? model) : EventArgs
{
  public Model? SelectedModel { get; } = model;
}

/// <summary>
/// Helper class to manage model filtering and selection for the components.
/// </summary>
public class ModelMenuHandler
{
  private readonly Func<string, Task<ResourceCollection<Model>>> _fetchModels;
  private readonly Func<string, Task<Model>>? _createModel;
  private readonly Func<Task<bool>>? _canCreateModel;
  private string? _newModelName;
  private ToolStripDropDown? _menu;
  private SearchToolStripMenuItem? _searchItem;
  private Model? SelectedModel { get; set; }

  public ResourceCollection<Model>? Models { get; set; }

  public event EventHandler<ModelSelectedEventArgs>? ModelSelected;

  public GhContextMenuButton ModelContextMenuButton { get; }

  /// <param name="createModel">When given, the menu offers to create a model named as the search text.</param>
  public ModelMenuHandler(
    Func<string, Task<ResourceCollection<Model>>> fetchModels,
    Func<string, Task<Model>>? createModel = null,
    Func<Task<bool>>? canCreateModel = null
  )
  {
    _fetchModels = fetchModels;
    _createModel = createModel;
    _canCreateModel = canCreateModel;
    ModelContextMenuButton = new GhContextMenuButton(
      "Select Model",
      "Select Model",
      "Left-click to select a model",
      PopulateMenu
    );
  }

  public void Reset()
  {
    _menu?.Items.Clear();
    _menu?.Close();
    SelectedModel = null;
    Models = null;
    RedrawMenuButton(null);
  }

  public void RedrawMenuButton(Model? model)
  {
    var suffix = ModelContextMenuButton.Enabled
      ? "Left-click to select another model."
      : "Selection is disabled due to component input.";
    if (model != null)
    {
      ModelContextMenuButton.Name = model.name;
      ModelContextMenuButton.NickName = model.id;
      ModelContextMenuButton.Description = $"{model.description ?? "No description"}\n\n{suffix}";
    }
    else
    {
      ModelContextMenuButton.Name = "Select Model";
      ModelContextMenuButton.NickName = "Model";
      ModelContextMenuButton.Description = "Left-click to select model";
    }
  }

  private async Task Refetch(string searchText)
  {
    Models = await _fetchModels.Invoke(searchText);
    var name = searchText.Trim();
    var taken = Models.items.Any(m => string.Equals(m.name, name, StringComparison.OrdinalIgnoreCase));
    _newModelName =
      _createModel != null && name.Length > 0 && !taken && (_canCreateModel == null || await _canCreateModel.Invoke())
        ? name
        : null;
    // NOTE: We shouldn't call PopulateMenu here bc it will reset the search item when search is happening, it borks the state.
    PopulateModelMenuItems(_menu!, _searchItem!);
  }

  private bool PopulateMenu(ToolStripDropDown menu)
  {
    menu.LayoutStyle = ToolStripLayoutStyle.VerticalStackWithOverflow;
    _menu = menu;
    _searchItem = new SearchToolStripMenuItem(menu, Refetch);

    if (Models == null)
    {
      _searchItem.AddMenuItem("No models were fetched");
      return true;
    }

    if (Models.items.Count == 0)
    {
      _searchItem.AddMenuItem(
        _createModel != null ? "Project has no models - type a name to create one" : "Project has no models"
      );
      return true;
    }

    PopulateModelMenuItems(_menu, _searchItem);

    return true;
  }

  private void PopulateModelMenuItems(ToolStripDropDown menu, SearchToolStripMenuItem searchItem)
  {
    var lastIndex = menu.Items.Count - 1;
    if (lastIndex >= 0)
    {
      // clean the existing items because we re-populate when user search
      for (int i = lastIndex; i > 1; i--)
      {
        menu.Items.RemoveAt(i);
      }
    }

    if (Models == null)
    {
      return;
    }

    foreach (var model in Models.items)
    {
      var desc = string.IsNullOrEmpty(model.description) ? "No description" : model.description;

      searchItem?.AddMenuItem(
        $"{model.name} - {desc}",
        (_, _) => OnModelSelected(model),
        SelectedModel?.id != model.id,
        SelectedModel?.id == model.id
      );
    }

    if (_newModelName is { } name)
    {
      if (Models.items.Count > 0)
      {
        searchItem?.AddMenuSeparator();
      }
      searchItem?.AddMenuItem($"Create model \"{name}\"", (_, _) => CreateAndSelect(name));
    }
  }

  // Only this click creates a model: a component that created one from an input would do so on every solution [ENG-12030].
  private async void CreateAndSelect(string name)
  {
    Model model;
    try
    {
      model = await _createModel!.Invoke(name);
    }
    catch (Exception ex) when (!ex.IsFatal())
    {
      // The SDK wraps the server's reason (a taken name, a refusal) in an AggregateException.
      var reason = ex is AggregateException aggregate ? aggregate.Flatten().InnerExceptions.FirstOrDefault() ?? ex : ex;
      MessageBox.Show($"The model could not be created: {reason.Message}", "Speckle");
      return;
    }
    _newModelName = null;
    OnModelSelected(model);
  }

  private void OnModelSelected(Model? model)
  {
    _menu?.Close();
    SelectedModel = model;
    RedrawMenuButton(model);
    ModelSelected?.Invoke(this, new ModelSelectedEventArgs(model));
  }
}
