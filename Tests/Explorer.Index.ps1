param([string]$Root = (Resolve-Path '.').Path)
$ErrorActionPreference = 'Stop'
$source = Get-Content ExplorerNameIndex.cs -Raw
$source = $source.Replace('Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)', '@"' + (Resolve-Path obj).Path + '"')
$test = @'
public static class IndexProbe
{
    public static async Task<string> Test(string root)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var index = ExplorerNameIndex.For(root);
        try
        {
            var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int count = 0;
            long first = -1;
            await index.Find("CrispHaze.csproj", path => { if (File.Exists(path) && unique.Add(path)) { if (count == 0) first = clock.ElapsedMilliseconds; count++; } return true; }, cts.Token);
            var cold = clock.ElapsedMilliseconds;
            if (index.Count == 0 || count == 0 && File.Exists(Path.Combine(root, "CrispHaze.csproj"))) throw new Exception("Missing project");
            clock.Restart();
            int again = 0;
            for (int i = 0; i < 10; i++)
                await index.Find("crisphaze.CSPROJ", p => { if (File.Exists(p)) again++; return true; }, cts.Token);
            double ms = clock.Elapsed.TotalMilliseconds / 10;
            if (again != count * 10) throw new Exception("Inconsistent cached matches");
            var canceled = new CancellationToken(true);
            try { await index.Find("cancel", _ => true, canceled); throw new Exception("Cancellation ignored"); }
            catch (OperationCanceledException) { }
            if (File.Exists(Path.Combine(root, "CrispHaze.csproj")))
            {
                var dir = Directory.CreateDirectory(Path.Combine(root, "obj", "index-" + Guid.NewGuid().ToString("N")));
                var name = Guid.NewGuid().ToString("N") + ".txt";
                File.WriteAllText(Path.Combine(dir.FullName, name), "test");
                bool seen = false;
                for (int i = 0; i < 50 && !seen; i++)
                {
                    await Task.Delay(50);
                    await index.Find(name, p => { seen = File.Exists(p); return false; }, cts.Token);
                }
                if (!seen) throw new Exception("No new file notification");
                Console.WriteLine("PASS file change visibility");
            }
            await index.Completion;
            return $"PASS native={index.Native}, {index.Count:N0} names, first result {first} ms, full pass {cold} ms, repeated lookup {ms:F2} ms, cancellation OK";
        }
        finally { ExplorerNameIndex.Reset(); }
    }
}
'@
Add-Type -TypeDefinition ("#nullable enable" + [Environment]::NewLine + $source + [Environment]::NewLine + $test)
[CrispHaze.IndexProbe]::Test($Root).GetAwaiter().GetResult()
