using System.Reflection;

var t = typeof(System.Windows.Forms.AxHost);
Console.WriteLine("--- IEnumConnectionPoints.Next signature ---");
var en = typeof(System.Runtime.InteropServices.ComTypes.IEnumConnectionPoints);
var nm = en.GetMethod("Next");
Console.WriteLine(nm.ToString());
foreach (var p in nm.GetParameters())
    Console.WriteLine($"PARAM: {p.Name} IsIn={p.IsIn} IsOut={p.IsOut} IsRetval={p.IsRetval} Type={p.ParameterType}");
Console.WriteLine("--- IConnectionPointContainer methods ---");
foreach (var m in typeof(System.Runtime.InteropServices.ComTypes.IConnectionPointContainer).GetMethods())
    Console.WriteLine(m.ToString());
Console.WriteLine("--- sink/ocx/event fields ---");
foreach (var f in t.GetFields(BindingFlags.NonPublic | BindingFlags.Instance)
                   .Where(f => f.Name.ToLower().Contains("sink") || f.Name.ToLower().Contains("ocx") || f.Name.ToLower().Contains("event")))
    Console.WriteLine($"FIELD: {f.FieldType.Name} {f.Name}");
Console.WriteLine("--- all non-public instance method names ---");
foreach (var m in t.GetMethods(BindingFlags.NonPublic | BindingFlags.Instance).OrderBy(m => m.Name))
    Console.WriteLine($"METH: {m.ReturnType.Name} {m.Name}({string.Join(",", m.GetParameters().Select(p => p.ParameterType.Name))})");
