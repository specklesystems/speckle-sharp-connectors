using NUnit.Framework;
using Rhino;
using Speckle.Connectors.Rhino.Extensions;
using Speckle.Converters.Rhino;
using Speckle.Sdk.Common;

namespace Speckle.Connectors.HostUnits.Tests;

public class HostUnitMappingTests
{
  [TestCase(UnitSystem.Miles, Units.Miles)]
  [TestCase(UnitSystem.Yards, Units.Yards)]
  public void RhinoConverter_MapsMilesAndYards(UnitSystem hostUnit, string expected)
  {
    Assert.That(new RhinoToSpeckleUnitConverter().ConvertOrThrow(hostUnit), Is.EqualTo(expected));
  }

  [TestCase(UnitSystem.Miles, Units.Miles)]
  [TestCase(UnitSystem.Yards, Units.Yards)]
  public void RhinoConnector_MapsMilesAndYards(UnitSystem hostUnit, string expected)
  {
    Assert.That(RhinoUnitsExtension.ToSpeckleString(hostUnit), Is.EqualTo(expected));
  }
}
