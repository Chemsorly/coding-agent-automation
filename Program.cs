using System;
using System.Reflection;
var asm = typeof(Octokit.ApiException).Assembly;
foreach (var n in new[]{"Octokit.ApiException","Octokit.ForbiddenException","Octokit.RateLimitExceededException","Octokit.SecondaryRateLimitExceededException","Octokit.AbuseException"}) {
  var t = asm.GetType(n)!;
  Console.WriteLine($"{n} : {t.BaseType}");
}
var ap = typeof(Octokit.ApiException);
foreach (var p in ap.GetProperties(BindingFlags.Public|BindingFlags.Instance))
  Console.WriteLine($"ApiException.{p.Name} : {p.PropertyType}");
var ir = asm.GetType("Octokit.IResponse")!;
foreach (var p in ir.GetProperties())
  Console.WriteLine($"IResponse.{p.Name} : {p.PropertyType}");
