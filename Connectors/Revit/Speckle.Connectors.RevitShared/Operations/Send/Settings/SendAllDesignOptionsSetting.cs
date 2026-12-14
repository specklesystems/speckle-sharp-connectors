using Speckle.Connectors.DUI.Settings;

namespace Speckle.Connectors.Revit.Operations.Send.Settings;

public class SendAllDesignOptionsSetting(bool value = SendAllDesignOptionsSetting.DEFAULT_VALUE) : ICardSetting
{
  public const string SETTING_ID = "sendAllDesignOptions";
  public const bool DEFAULT_VALUE = false;

  public string? Id { get; set; } = SETTING_ID;
  public string? Title { get; set; } = "Include design options the view hides";
  public string? Description { get; set; } =
    "Host elements record option name, set, and whether that option is primary, checked or not. Main Model is the name alone. This group sits beside the Design Option parameter. Checking this, on a view publish, adds model elements from options the view hides. The card's element list stays the view. Annotations stay out. A selection stays what you picked. A category publish already has every option. Linked elements are not labelled.";
  public string? Type { get; set; } = "boolean";
  public object? Value { get; set; } = value;
  public List<string>? Enum { get; set; }
}
