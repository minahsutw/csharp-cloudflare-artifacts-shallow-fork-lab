using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

// Cloudflare Artifacts, second look: shallow fork + repo-scoped tokens.
//
//   ACCOUNT_ID            Cloudflare account id
//   CLOUDFLARE_API_TOKEN  API token with Artifacts Read + Edit
//   ARTIFACTS_NAMESPACE   optional, default "default"
//
// The flow creates two throwaway repos (a template with two commits, a side
// branch and a tag, plus an empty target), shallow-forks the template's first
// commit into the target, then probes what read/write repo tokens can and
// cannot do. Tokens are only ever passed to git via http.extraHeader and are
// never printed.

var checks = new List<(string Name, bool Ok)>();
void Check(string name, bool ok, string detail)
{
    checks.Add((name, ok));
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}  {detail}");
}

var accountId = Environment.GetEnvironmentVariable("ACCOUNT_ID");
var apiToken = Environment.GetEnvironmentVariable("CLOUDFLARE_API_TOKEN");
var ns = Environment.GetEnvironmentVariable("ARTIFACTS_NAMESPACE") ?? "default";
if (string.IsNullOrWhiteSpace(accountId) || string.IsNullOrWhiteSpace(apiToken))
{
    Console.WriteLine("Set ACCOUNT_ID and CLOUDFLARE_API_TOKEN.");
    return 2;
}

var suffix = DateTime.UtcNow.ToString("yyyyMMddHHmmss");
var templateName = $"csharp-artifacts-template-{suffix}";
var targetName = $"csharp-artifacts-target-{suffix}";
var baseUrl = $"https://api.cloudflare.com/client/v4/accounts/{accountId}/artifacts/namespaces/{ns}";

using var http = new HttpClient();
http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiToken);

async Task<(int Status, JsonElement Result)> PostJson(string url, object payload)
{
    using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
    using var response = await http.PostAsync(url, content);
    var body = await response.Content.ReadAsStringAsync();
    using var doc = JsonDocument.Parse(body);
    var result = doc.RootElement.TryGetProperty("result", out var r) ? r.Clone() : default;
    return ((int)response.StatusCode, result);
}

static (int Exit, string Out) Git(string workDir, params string[] args)
{
    var psi = new ProcessStartInfo("git")
    {
        WorkingDirectory = workDir,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
    };
    psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
    foreach (var a in args) psi.ArgumentList.Add(a);
    using var p = Process.Start(psi)!;
    var stdout = p.StandardOutput.ReadToEnd();
    var stderr = p.StandardError.ReadToEnd();
    p.WaitForExit();
    return (p.ExitCode, (stdout + stderr).Trim());
}

static string Auth(string token) => $"http.extraHeader=Authorization: Bearer {token}";
static string Short(string hash) => hash.Length > 12 ? hash[..12] : hash;

// 1. Template repo, then an empty target repo for the shallow fork.
var (templateStatus, template) = await PostJson($"{baseUrl}/repos", new { name = templateName });
Check("create template repo", templateStatus == 201, $"HTTP {templateStatus} {templateName}");
var templateRemote = template.GetProperty("remote").GetString()!;
var templateToken = template.GetProperty("token").GetString()!;

var (targetStatus, target) = await PostJson($"{baseUrl}/repos", new { name = targetName });
Check("create empty target repo", targetStatus == 201, $"HTTP {targetStatus} {targetName}");
var targetRemote = target.GetProperty("remote").GetString()!;

// 2. Two commits locally: the second deletes legacy.txt. A side branch and a
//    tag exist so the fork result can prove they were not copied.
var workRoot = Path.Combine(Path.GetTempPath(), $"artifacts-shallow-{Guid.NewGuid():N}");
var seedDir = Path.Combine(workRoot, "seed");
Directory.CreateDirectory(seedDir);
Git(seedDir, "init", "-b", "main");
Git(seedDir, "config", "user.name", "Artifacts Lab");
Git(seedDir, "config", "user.email", "lab@example.com");
await File.WriteAllTextAsync(Path.Combine(seedDir, "keep.txt"), "version 1\n");
await File.WriteAllTextAsync(Path.Combine(seedDir, "legacy.txt"), "deleted in commit 2\n");
Git(seedDir, "add", ".");
Git(seedDir, "commit", "-m", "template v1");
var firstCommit = Git(seedDir, "rev-parse", "HEAD").Out;
var firstTree = Git(seedDir, "rev-parse", "HEAD^{tree}").Out;
Git(seedDir, "branch", "side-branch");
Git(seedDir, "tag", "v1-tag");
await File.WriteAllTextAsync(Path.Combine(seedDir, "keep.txt"), "version 2\n");
File.Delete(Path.Combine(seedDir, "legacy.txt"));
Git(seedDir, "add", "-A");
Git(seedDir, "commit", "-m", "template v2: drop legacy.txt");

Git(seedDir, "remote", "add", "origin", templateRemote);
var push = Git(seedDir, "-c", Auth(templateToken), "push", "origin", "main", "side-branch", "v1-tag");
Check("push template (main + branch + tag)", push.Exit == 0,
    push.Exit == 0 ? $"first commit {Short(firstCommit)}" : push.Out.Split('\n').LastOrDefault() ?? "");

// 3. Shallow fork the first commit into the empty target.
var (forkStatus, fork) = await PostJson($"{baseUrl}/repos/{targetName}/shallow-fork",
    new { source = new { @namespace = ns, name = templateName }, commit = firstCommit });
Check("shallow fork first commit", forkStatus is 200 or 201, $"HTTP {forkStatus}");
var forkTree = forkStatus is 200 or 201 ? fork.GetProperty("tree").GetString()! : "";
var forkObjects = forkStatus is 200 or 201 ? fork.GetProperty("objects").GetInt32() : -1;
Check("fork tree equals source commit tree", forkTree == firstTree,
    $"tree {Short(forkTree)} objects {forkObjects}");

// 4. Repo-scoped tokens for the target: one read, one write, one hour each.
var (readStatus, readTokenResult) = await PostJson($"{baseUrl}/tokens",
    new { repo = targetName, scope = "read", ttl = 3600 });
var readToken = readTokenResult.GetProperty("plaintext").GetString()!;
Check("mint target read token", readStatus == 201,
    $"HTTP {readStatus} expires {readTokenResult.GetProperty("expires_at").GetString()}");
var (writeStatus, writeTokenResult) = await PostJson($"{baseUrl}/tokens",
    new { repo = targetName, scope = "write", ttl = 3600 });
var writeToken = writeTokenResult.GetProperty("plaintext").GetString()!;
Check("mint target write token", writeStatus == 201, $"HTTP {writeStatus}");

// 5. Clone the target with the read token and inspect what arrived.
var clone = Git(workRoot, "-c", Auth(readToken), "clone", targetRemote, "clone");
Check("read token clones target", clone.Exit == 0, clone.Exit == 0 ? "clone/ created" : "clone failed");
var cloneDir = Path.Combine(workRoot, "clone");
if (clone.Exit == 0)
{
    var count = Git(cloneDir, "rev-list", "--count", "HEAD").Out;
    Check("target history is exactly one commit", count == "1", $"rev-list --count = {count}");
    Check("file deleted in commit 2 is present", File.Exists(Path.Combine(cloneDir, "legacy.txt")),
        "legacy.txt exists, so the fork took commit 1, not latest");
    var branches = Git(cloneDir, "branch", "-r").Out;
    var tags = Git(cloneDir, "tag", "-l").Out;
    Check("no side branch or tag copied",
        !branches.Contains("side-branch") && tags.Length == 0,
        $"remote branches: {branches.Replace("\n", ", ").Trim()} tags: {(tags.Length == 0 ? "(none)" : tags)}");
}

// 6. Scope boundaries: the target read token must not open the template,
//    and must not push.
var crossClone = Git(workRoot, "-c", Auth(readToken), "clone", templateRemote, "cross");
Check("target read token cannot clone template", crossClone.Exit != 0,
    $"git exit {crossClone.Exit}");
if (clone.Exit == 0)
{
    await File.WriteAllTextAsync(Path.Combine(cloneDir, "probe.txt"), "read-token push probe\n");
    Git(cloneDir, "config", "user.name", "Artifacts Lab");
    Git(cloneDir, "config", "user.email", "lab@example.com");
    Git(cloneDir, "add", "probe.txt");
    Git(cloneDir, "commit", "-m", "probe");
    var readPush = Git(cloneDir, "-c", Auth(readToken), "push", "origin", "main");
    Check("read token cannot push", readPush.Exit != 0, $"git exit {readPush.Exit}");

    var writePush = Git(cloneDir, "-c", Auth(writeToken), "push", "origin", "main");
    Check("write token can push", writePush.Exit == 0,
        writePush.Exit == 0 ? "main -> main" : writePush.Out.Split('\n').LastOrDefault() ?? "");
}

// Operation accounting for this exact flow, using the published ratios:
// create/push/pull/fork = 1 each, token mint = 1/5. Whether the two
// rejected git attempts above are billed is not documented, so both totals
// are printed instead of picking one.
const double known = 2 /* creates */ + 1 /* template push */ + 1 /* shallow fork */
    + 1 /* target clone */ + 1 /* write push */ + 2 * 0.2 /* token mints */;
Console.WriteLine($"OPS  known billed operations = {known:0.0}; " +
    $"if the 2 rejected attempts also bill, {known + 2:0.0}");
Console.WriteLine($"OPS  Workers Free 1,000/day fits {Math.Floor(1000 / known):0} to " +
    $"{Math.Floor(1000 / (known + 2)):0} runs of this flow per day, storage aside");

var passed = checks.Count(c => c.Ok);
Console.WriteLine($"--- {passed}/{checks.Count} PASS");
return passed == checks.Count ? 0 : 1;
