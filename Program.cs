var r = new R { P = null };
r.P!.Id.ToString();
r.P.Kind.ToString();
class R { public P? P { get; set; } }
class P { public int Id { get; set; } public int Kind { get; set; } }
