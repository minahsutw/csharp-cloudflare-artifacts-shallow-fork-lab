# [C#] Cloudflare Artifacts, part 2: shallow fork copies one commit, repo tokens open one repo

![cover](assets/cover.png)

[繁體中文](README.md)

The previous lab created a repo over the REST API and pushed/cloned it with plain git. This one goes after the two features that actually shape an architecture: shallow fork and repo-scoped tokens. The scenario is the platform shape — one template repo, and every customer (or agent task) gets a clean copy to work in, touching nothing else.

A regular fork copies history and refs. A shallow fork copies the files of one chosen commit into a pre-created empty repo, which then starts from a single parentless commit. The verification is designed so copying the wrong version cannot hide: the template has two commits, the second deletes `legacy.txt`, and there is also a side branch and a tag. The shallow fork targets the first commit. If `legacy.txt` exists in the target, history is exactly one commit, and neither the branch nor the tag came along, the copy provably took the pinned version rather than the latest state. The returned tree hash matches the source commit exactly (`f7d24d166c4d`, 4 objects), and all three checks hold.

For tokens I tested boundaries, not features: the target's read token clones the target, but cloning the template with it is rejected (git exit 128), and pushing with it is rejected too; only the write token pushes. A leaked customer/agent credential therefore has a blast radius of one repo plus its expiry (ttl 3600 seconds here; the API allows 60 seconds to one year). That, to me, is the most valuable part of Artifacts for agent platforms: the execution environment never needs an account-level token.

![verify output](assets/verify-output.png)

Actual output (.NET SDK 11.0.101, net11.0, git 2.43.0, measured against the real service, not a local simulation; credentials travel only via environment variables and `http.extraHeader`, and `example.com` in the sample is a placeholder):

```text
PASS  create template repo  HTTP 201 csharp-artifacts-template-20261222215953
PASS  create empty target repo  HTTP 201 csharp-artifacts-target-20261222215953
PASS  push template (main + branch + tag)  first commit 943ba3922bbe
PASS  shallow fork first commit  HTTP 201
PASS  fork tree equals source commit tree  tree f7d24d166c4d objects 4
PASS  mint target read token  HTTP 201 expires 2026-12-22T23:00:01.924Z
PASS  mint target write token  HTTP 201
PASS  read token clones target  clone/ created
PASS  target history is exactly one commit  rev-list --count = 1
PASS  file deleted in commit 2 is present  legacy.txt exists, so the fork took commit 1, not latest
PASS  no side branch or tag copied  remote branches: origin/HEAD -> origin/main,   origin/main tags: (none)
PASS  target read token cannot clone template  git exit 128
PASS  read token cannot push  git exit 128
PASS  write token can push  main -> main
OPS  known billed operations = 6.4; if the 2 rejected attempts also bill, 8.4
OPS  Workers Free 1,000/day fits 156 to 119 runs of this flow per day, storage aside
--- 14/14 PASS
```

The full flow takes about 14 seconds, 14/14 PASS. The shallow-fork response already returns `tree` and `objects`, so the copy can be verified without cloning; the program clones anyway because it also needs to probe the token boundaries.

Cost, using official pricing once (checked 2026-12-23): Workers Free includes 1,000 operations per day and 100 MB total storage (32 MB per repo); Workers Paid includes the first 10,000 operations and 1 GB of storage per month, then US$0.15 per 1,000 operations and US$0.50 per GB-month. Create/push/pull (including clone and fetch)/fork/delete each count as 1 operation, content reads bill at 100:1, and token creation/revocation at 5:1. By that accounting this flow bills a known 6.4 operations (two creates, one push, one shallow fork, one clone, one write push, plus 0.4 for two token mints). Whether the two rejected git attempts bill is not documented, so the program prints both totals: the Free tier fits roughly 119 to 156 runs of this exact flow per day, storage aside. That is a run count, not a traffic capacity — in practice the 100 MB storage ceiling binds long before operations do.

One open question remains: rejected-operation billing is undocumented, so the range stays. If Cloudflare publishes the rule, the OPS math in the sample needs updating, which is exactly why the counting logic lives in the code instead of only in this article.

## Code

```csharp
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
```

## Reference

- Cloudflare Artifacts REST API: https://developers.cloudflare.com/artifacts/api/rest-api/
- Fork repositories from templates: https://developers.cloudflare.com/artifacts/guides/fork-from-templates/
- Artifacts pricing: https://developers.cloudflare.com/artifacts/platform/pricing/ (checked 2026-12-23)
