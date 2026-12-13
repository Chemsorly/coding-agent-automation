using System.Text.RegularExpressions;

var oldRx = new Regex(@"^\+\s*(?:public|internal|protected|private)(?:[\s\w<>\[\],?.]+?)\s+(\w+)\s*[(<]", RegexOptions.Multiline);
var newRx = new Regex(@"^\+\s*(?:public|internal|protected|private)(?:\s+(?:internal|protected|private))?\s+" +
    @"(?:(?:static|async|override|virtual|sealed|new|extern|unsafe|partial|readonly|abstract)\s+)*" +
    @"(?:[\w<>\[\]?.]+(?:[ \t]*,[ \t]*[\w<>\[\]?.]+)*)\s+(\w+)\s*[(<]", RegexOptions.Multiline);

var lines = new[] {
 "+    public async Task<Result> ProcessAsync(",
 "+    public static IReadOnlyList<string> DoWork(",
 "+    protected override async Task<IReadOnlyList<string>> LoadAsync(",
 "+    public Task<Result> Foo(",
 "+    public async Task FooAsync(",
 "+    public Dictionary<string, int> Map(",
 "+    protected internal void Run(",
 "+    private protected void Stop(",
 "+    public async Task<Dictionary<string, List<int>>> Nested(",
 "+    public T Get<T>(string key)",
 "+++ b/src/Foo.cs",
};

foreach (var l in lines)
{
    string Old() { var m = oldRx.Match(l); return m.Success ? m.Groups[1].Value : "<none>"; }
    string New() { var m = newRx.Match(l); return m.Success ? m.Groups[1].Value : "<none>"; }
    Console.WriteLine($"{l}\n    old={Old()}  new={New()}");
}
