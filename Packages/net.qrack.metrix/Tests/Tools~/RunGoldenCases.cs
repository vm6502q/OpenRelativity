using System;
using System.Diagnostics;
using Metrix.Tests;
public static class Program {
  public static int Main(string[] args) {
    var sw = Stopwatch.StartNew();
    var res = MetrixGoldenCases.RunAll(args[0]);
    bool ok = true;
    foreach (var r in res) { Console.WriteLine(r); ok &= r.Passed; }
    Console.WriteLine("total " + sw.Elapsed.TotalSeconds.ToString("F1") + " s, " + (ok ? "ALL PASS" : "FAILURES"));
    return ok ? 0 : 1;
  }
}
