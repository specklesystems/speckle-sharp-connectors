using Speckle.Connectors.DUI.Settings;

namespace Speckle.Connectors.Revit.Operations.Send.Settings;

public class SendAllDesignOptionsSetting(bool value = SendAllDesignOptionsSetting.DEFAULT_VALUE) : ICardSetting
{
  public const string SETTING_ID = "sendAllDesignOptions";
  public const bool DEFAULT_VALUE = false;

  public string? Id { get; set; } = SETTING_ID;
  public string? Title { get; set; } = "Include every design option";
  public string? Description { get; set; } =
    "Checking this adds model elements from options a view hides and from options a category list leaves out. It does not change a selection. The card's element list stays as it is. Annotations stay out. Linked models are unchanged.";
  public string? Type { get; set; } = "boolean";
  public object? Value { get; set; } = value;
  public List<string>? Enum { get; set; }
}
