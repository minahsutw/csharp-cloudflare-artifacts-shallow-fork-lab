# [C#] Cloudflare Artifacts 進階: Shallow Fork 只複製一個 commit，repo token 只開一個 repo

![cover](assets/cover.png)

[English](README.en.md)

上一篇用 REST API 建了 repo，再用一般 git push/clone。這篇往下走兩個真正影響架構決策的功能：shallow fork 與 repo-scoped token。情境是平台型產品常見的形狀——有一份 template repo，每個客戶（或每個 agent 任務）要拿到一份乾淨的副本開始工作，而且只能碰自己的那一份。

Shallow fork 和一般 fork 的差別在複製的單位：一般 fork 複製歷史與 refs，shallow fork 只把某一個 commit 的檔案複製進一個先建好的空 repo，新 repo 從一個沒有 parent 的新 commit 開始。我的驗證設計刻意讓「複製錯版本」無所遁形：template 有兩個 commit，第二個 commit 刪掉 `legacy.txt`，另外還有 side branch 與 tag；shallow fork 指定第一個 commit。如果 target 裡 `legacy.txt` 存在、歷史只有一個 commit、branch 與 tag 都不在，就證明複製的是指定版本而不是最新狀態。結果 tree hash 與來源 commit 完全相同（`f7d24d166c4d`，objects 4），三項都成立。

Token 這邊測的是邊界而不是功能：target 的 read token 可以 clone target，但拿去 clone template 被拒（git exit 128），拿去 push 也被拒；write token 才能 push。換句話說，發給客戶或 agent 的憑證就算外洩，爆炸半徑就是那一個 repo 加上到期時間（這裡 ttl 設 3600 秒，API 允許 60 秒到一年）。這是我認為 Artifacts 對 agent 平台最有價值的設計：不需要把帳號級 token 交給執行環境。

![verify output](assets/verify-output.png)

實際輸出（.NET SDK 11.0.101，net11.0，git 2.43.0，正式服務實測，非本機模擬；憑證只經環境變數與 `http.extraHeader` 傳遞，範例中的 `example.com` 為 placeholder）：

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

完整流程約 14 秒，14/14 PASS。值得注意的是 shallow fork 回應直接給 `tree` 與 `objects`，不用 clone 回來就能驗證複製結果，程式裡我還是 clone 了，因為要順便驗 token 邊界。

成本面用官方價格算一次（查證日期 2026-12-23）：Workers Free 是每天 1,000 operations、100 MB 總儲存（單 repo 上限 32 MB）；Workers Paid 每月前 10,000 operations 與 1 GB 儲存含在方案內，之後 operations 每 1,000 次 US$0.15、儲存每 GB-month US$0.50。計費口徑是 create/push/pull（含 clone、fetch）/fork/delete 各 1 operation，內容讀取 100:1，token 建立/撤銷 5:1。照這個口徑，本次流程已知計費 6.4 operations（create×2、push、shallow fork、clone、write push 各 1，token×2 計 0.4）；兩個被拒的 git 嘗試是否計費，官方文件沒有寫，所以我把兩種算法都印出來：Free 額度一天大約能跑 119 到 156 輪這樣的完整流程，儲存另計。這個數字是「流程輪數」不是可承受流量——真正的瓶頸通常先撞到 100 MB 總儲存，而不是 operations。

一個還沒解的問題：被拒的操作到底計不計費，我在文件裡找不到，只能保留區間。如果之後官方補上口徑，程式裡的 OPS 計算要跟著改，這也是我把計數邏輯寫進範例而不是只寫在文章裡的原因。

## 程式碼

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
- Artifacts pricing: https://developers.cloudflare.com/artifacts/platform/pricing/ （查證日期 2026-12-23）
