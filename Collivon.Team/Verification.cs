using Microsoft.AspNetCore.SignalR;

namespace Collivon.Collaboration;

internal record Verification(string Image, string Command, Page[] Files, CancellationToken Stop)
{
    public static Verification? Select(Page[] files, Page[] edits, string? runtime, CancellationToken stop)
    {
        static string? Runtime(Page file) => Path.GetExtension(file.Name).ToLowerInvariant() switch
        {
            ".cs" or ".csproj" or ".xaml" => "dotnet",
            ".py" => "python",
            ".go" => "go",
            ".java" => "java",
            ".rs" => "rust",
            ".cc" or ".cpp" or ".cxx" or ".hpp" or ".h" => "cpp",
            ".ts" => "typescript",
            ".js" or ".cjs" or ".mjs" => "node",
            _ => null
        };
        var targets = edits.Select(Runtime).OfType<string>().Distinct().ToArray();
        // The model can choose a language, never the Docker image or command.
        if (targets.Length == 1) runtime = targets[0];
        else if (targets.Length > 1 && !targets.Contains(runtime)) return null;
        else if(targets.Length==0)
        {
            var detected=files.Select(Runtime).OfType<string>().Distinct().ToArray();
            if(detected.Length==1) runtime=detected[0];
            else if(runtime==null || !detected.Contains(runtime)) return null;
        }
        var projects = files.Where(f => f.Name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (runtime == "dotnet" && projects.Length > 0)
        {
            // Paths have passed Room.Validate, which rejects quotes and shell metacharacters.
            var commands = new List<string> { "set -e", "export DOTNET_CLI_UI_LANGUAGE=en" };
            foreach (var p in projects)
                commands.Add($"dotnet build './{p.Name}' -p:EnableWindowsTargeting=true -p:NuGetAudit=false -p:UseAppHost=false --disable-build-servers -v:q");
            var tests = projects.Where(p => Path.GetFileName(p.Name).Equals("SmokeTests.csproj", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (tests.Length == 0)
                commands.Add("echo 'Missing portable net10.0 SmokeTests.csproj console tests'; exit 3");
            foreach (var test in tests)
                commands.Add($"dotnet run --no-build --no-restore --project './{test.Name}' -p:UseAppHost=false");
            return new(projects.Any(p=>p.Text.Contains("<PackageReference",StringComparison.OrdinalIgnoreCase)) ? "collivon-cache-dotnet:1" : "collivon-wpf-check:10", string.Join('\n',commands), files,stop);
        }
        string? command=runtime switch
        {
            "java" => """
                mkdir -p /work/classes
                find . -name '*.java' -print0 | xargs -0 javac -encoding UTF-8 -d /work/classes
                java -ea -cp /work/classes SmokeTests
                """,
            "go" => """
                export GOTMPDIR=/work GOMAXPROCS=1 GOFLAGS=-p=1
                if [ ! -f go.mod ]; then go mod init example.local/team; fi
                go test -count=1 -v ./... > /tmp/report || { cat /tmp/report; exit 1; }
                cat /tmp/report
                grep -Eq '^--- PASS:' /tmp/report
                """,
            "rust" => """
                export CARGO_BUILD_JOBS=1 RUST_TEST_THREADS=1
                if [ -f Cargo.toml ]; then
                  cargo test --offline --quiet > /tmp/report || { cat /tmp/report; exit 1; }
                else
                  main=lib.rs; if [ ! -f lib.rs ]; then main=main.rs; fi
                  rustc --edition 2021 --test "$main" -o /work/tests
                  /work/tests > /tmp/report || { cat /tmp/report; exit 1; }
                fi
                cat /tmp/report
                grep -Eq 'test result: ok. [1-9]' /tmp/report
                """,
            "cpp" => """
                test -f SmokeTests.cpp || { echo 'Missing SmokeTests.cpp'; exit 3; }
                find . \( -name '*.cpp' -o -name '*.cc' -o -name '*.cxx' \) ! -name 'main.cpp' -print0 | xargs -0 g++ -std=c++20 -I. -o /work/tests
                /work/tests
                """,
            "typescript" => """
                find . -name '*.ts' -print0 | xargs -0 tsc --outDir /work/out --target es2022 --module commonjs --strict
                cd /work/out
                node --test --test-reporter=tap > /tmp/report || { cat /tmp/report; exit 1; }
                cat /tmp/report
                grep -Eq '^# pass [1-9]' /tmp/report
                """,
            _=>null
        };
        if(command!=null) return new("collivon-languages:1","set -e\n"+command,files,stop);
        if (runtime == "python")
            return new(files.Any(p=>p.Name=="requirements.txt") ? "collivon-cache-python:1" : "python:3.13-alpine", """
                set -e
                if [ -f requirements.txt ]; then
                  python -m pip install --no-cache-dir --no-index --only-binary=:all: --find-links=/wheels --target /tmp/lib -r requirements.txt
                  export PYTHONPATH=/tmp/lib
                fi
                python -m compileall -q .
                python -c 'import unittest,sys; suite=unittest.defaultTestLoader.discover("."); r=unittest.TextTestRunner(verbosity=2).run(suite); sys.exit(0 if r.testsRun>len(r.skipped) and r.wasSuccessful() else 1)'
                """,files,stop);
        if (runtime == "node")
            return new(files.Any(p=>p.Name=="package.json" && p.Text.Contains("\"dependencies\"")) ? "collivon-cache-node:1" : "node:22-alpine", """
                set -e
                if [ -d /opt/cache/node_modules ]; then
                  node -e 'const deps=require("./package.json").dependencies||{}, cache=require("/opt/cache/package.json").dependencies; for(const [name,v] of Object.entries(deps)) if(cache[name]!==v) throw Error("Missing exact cached package "+name+"@"+v)'
                  ln -s /opt/cache/node_modules node_modules
                fi
                find . \( -name '*.js' -o -name '*.mjs' -o -name '*.cjs' \) -exec sh -c 'for f do node --check "$f" || exit 1; done' sh {} +
                node --test --test-reporter=tap > /tmp/report || { cat /tmp/report; exit 1; }
                cat /tmp/report
                grep -Eq '^# pass [1-9]' /tmp/report
                """,files,stop);
        return null;
    }
}

internal sealed partial class Room
{
    public void CheckSnapshot(string id, string expected, Dictionary<string,int> versions)
    {
        if (!SameSnapshot(id, expected, versions))
            throw new HubException("대화방 또는 프로젝트가 변경됐습니다. 동기화 후 다시 확인하세요.");
    }

    bool SameSnapshot(string id, string expected, Dictionary<string,int> versions)
    {
        RequireDriver(id);
        if (channel != expected || versions == null) throw new HubException("대화방이 변경됐습니다. 동기화 후 다시 확인하세요.");
        return versions.Count == pages.Count && pages.All(p => versions.GetValueOrDefault(p.Key) == p.Value.Revision);
    }

    public Task<WorkCard> CheckedProposal(string id, string expected, Dictionary<string,int> versions, WorkCard card, Page[] edits)
    {
        if (!SameSnapshot(id, expected, versions) && card != null)
        {
            var detail = "작업 중 팀 파일이 변경됐습니다. 반영 전에 다시 검증하세요.\n" + card.Detail;
            card = card with { Detail = detail[..Math.Min(detail.Length, 2000)] };
        }
        return SaveCard(id, card!, edits);
    }

    public Task<bool> VerifyProject(string id,string space,Dictionary<string,int> versions,string file)
    {
        if(space!=roomId || !pages.TryGetValue(file,out var focus)) throw new HubException("현재 방의 파일을 선택하세요.");
        CheckSnapshot(id,channel,versions);
        var check=Verification.Select(pages.Values.ToArray(),[focus],null,shutdown) ??
            throw new HubException("환경을 결정할 수 없습니다. 검증할 언어의 소스 파일을 선택하세요.");
        return Start(id,check.Command,focus.Name,focus.Revision,check:check);
    }

    public async Task<Task<RunInfo>> Verify(string id, string expected, Dictionary<string,int> versions, Page[] edits, string? runtime, CancellationToken stop)
    {
        if (!SameSnapshot(id,expected,versions))
            return Task.FromResult(new RunInfo("",Person(id).Name,"","","작업 중 팀 파일 변경 · 자동 검증 생략"));
        if (edits is not { Length: > 0 and <= 20 }) throw new HubException("자동 검증은 변경 파일 1~20개를 지원합니다.");
        var files = ValidateChanges(edits).Values.ToArray();
        if (edits.Sum(p => p.Text.Length) > 120000) throw new HubException("변경안은 최대 12만 자입니다.");
        var check = Verification.Select(files,edits,runtime,stop);
        if (check == null) return Task.FromResult(new RunInfo("",Person(id).Name,"","","검증 환경 미확인"));
        var first = pages.Values.First();
        await Start(id,check.Command,first.Name,first.Revision,check:check);
        return execution!;
    }
}
