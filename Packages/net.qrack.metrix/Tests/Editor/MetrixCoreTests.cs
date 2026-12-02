// Unity Test Runner wrapper for MetrixGoldenCases (EditMode).

using System.IO;
using NUnit.Framework;

namespace Metrix.Tests {
public class MetrixCoreTests {
  static string GoldenDir { get { return Path.GetFullPath("Packages/net.qrack.metrix/Tests/Golden"); } }

  [Test]
  public void CoreMatchesPythonGoldenCases() {
    foreach (var r in MetrixGoldenCases.RunAll(GoldenDir)) {
      TestContext.Progress.WriteLine(r.ToString());
      Assert.IsTrue(r.Passed, r.ToString());
    }
  }
}
}
