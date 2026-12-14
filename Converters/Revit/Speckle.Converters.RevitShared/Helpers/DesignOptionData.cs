namespace Speckle.Converters.RevitShared.Helpers;

/// <summary>
/// Same membership values as rvextract (ENG-10900), so a desktop publish and a server conversion match (ENG-10901).
/// </summary>
public static class DesignOptionData
{
  public const string MAIN_MODEL_NAME = "Main Model";

  // rvextract writes "all" or "view" on the host model row, and only when the document has a set.
  // "selection" is a desktop selection publish; rvextract never writes it.
  public const string SCOPE_ALL = "all";
  public const string SCOPE_VIEW = "view";
  public const string SCOPE_SELECTION = "selection";

  // ODA DesignOption.getName() is the bare name. Element.Name appends " (primary)" on the primary
  // option, in English, so OPTION_NAME wins. A localised suffix on the fallback would survive.
  public static string OptionName(DB.DesignOption option)
  {
    if (option.get_Parameter(DB.BuiltInParameter.OPTION_NAME)?.AsString() is { Length: > 0 } parameterName)
    {
      return parameterName;
    }

    string name = option.Name;
    const string PRIMARY_SUFFIX = " (primary)";
    return option.IsPrimary && name.EndsWith(PRIMARY_SUFFIX, StringComparison.Ordinal)
      ? name[..^PRIMARY_SUFFIX.Length]
      : name;
  }

  public static DB.ElementId SetId(DB.DesignOption option) =>
    option.get_Parameter(DB.BuiltInParameter.OPTION_SET_ID)?.AsElementId() ?? DB.ElementId.InvalidElementId;

  public static long IdValue(DB.ElementId id) =>
#if REVIT2024_OR_GREATER
    id.Value;
#else
    id.IntegerValue;
#endif
}
