using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

var path = args.Length > 0 ? args[0] : throw new ArgumentException("model path required");
using var session = new InferenceSession(path);
if (args.Length >= 3 && args[1] == "--batch")
{
    var dictPath = args[2];
    var dict = File.ReadAllLines(dictPath).ToList();
    var samplesDir = Path.GetDirectoryName(Path.GetFullPath(args[3]));
    foreach (var line in File.ReadLines(args[3]))
    {
        var parts = line.Split('\t');
        var bytes = File.ReadAllBytes(Path.Combine(samplesDir!, parts[0]));
        var data = new float[bytes.Length / 4];
        Buffer.BlockCopy(bytes, 0, data, 0, bytes.Length);
        var width = int.Parse(parts[1]);
        var tensor = new DenseTensor<float>(new Memory<float>(data), new[] { 1, 3, 48, width });
        var inputs = new List<NamedOnnxValue> { NamedOnnxValue.CreateFromTensor("x", tensor) };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var outputs = session.Run(inputs);
        sw.Stop();
        var logits = outputs.First().AsTensor<float>();
        var dims = logits.Dimensions.ToArray();
        int steps = dims[1], classes = dims[2];
        var chars = new List<string>();
        var confs = new List<float>();
        int prev = 0;
        for (int t = 0; t < steps; t++)
        {
            int best = 0; float val = float.NegativeInfinity;
            for (int c = 0; c < classes; c++)
            {
                var v = logits[0, t, c];
                if (v > val) { val = v; best = c; }
            }
            if (best != 0 && best != prev)
            {
                string ch = best <= dict.Count ? dict[best - 1] : (best == dict.Count + 1 ? " " : "?");
                chars.Add(ch);
                confs.Add(val);
            }
            prev = best;
        }
        var got = string.Concat(chars);
        Console.WriteLine($"[{parts[2]}] expected={parts[3]} got={got} match={(got == parts[3] ? "YES" : "NO")} "
            + $"avg={confs.DefaultIfEmpty(0).Average():F3} min={confs.DefaultIfEmpty(0).Min():F3} ms={sw.ElapsedMilliseconds} W={width}");
    }
    return;
}
Console.WriteLine("INPUTS");
foreach (var (name, meta) in session.InputMetadata)
    Console.WriteLine($"{name}: {meta.ElementType} [{string.Join(",", meta.Dimensions)}]");
Console.WriteLine("OUTPUTS");
foreach (var (name, meta) in session.OutputMetadata)
    Console.WriteLine($"{name}: {meta.ElementType} [{string.Join(",", meta.Dimensions)}]");
