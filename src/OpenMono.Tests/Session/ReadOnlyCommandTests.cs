using FluentAssertions;
using OpenMono.Session;

namespace OpenMono.Tests.Session;

public class ReadOnlyCommandTests
{
    [Theory]
    [InlineData("git status")]
    [InlineData("git -C /repo log --oneline -5")]
    [InlineData("git diff HEAD~1 -- src")]
    [InlineData("git branch -a")]
    [InlineData("grep -rn foo src | head -20")]
    [InlineData("rg -n 'a|b' src | head")]
    [InlineData("cd /workspace && ls -la")]
    [InlineData("cd /workspace/server && FOO=1 cat appsettings.json | wc -l")]
    [InlineData("find . -name '*.cs' -type f")]
    [InlineData("docker ps -a 2>&1 | tail -5")]
    [InlineData("docker logs --tail 50 web 2>/dev/null")]
    [InlineData("dotnet --info")]
    [InlineData("dotnet --list-sdks")]
    [InlineData("echo hello")]
    [InlineData("sed -n '1,20p' file.txt")]
    [InlineData("sleep 2 && ps aux | grep dotnet")]
    [InlineData("pwd; which node || echo none")]
    [InlineData("grep -E \"foo|bar\" src && echo 'a > b; c'")]
    public void ReadOnly(string command) => ReadOnlyCommand.IsReadOnly(command).Should().BeTrue();

    [Theory]
    [InlineData("cd /workspace/server && dotnet ef database update --context AppDbContext")]
    [InlineData("cd /w && export PATH=\"$PATH:/x\" && Conn=\"Host=h\" dotnet ef database update")]
    [InlineData("cat file > out.txt")]
    [InlineData("echo x >> .env")]
    [InlineData("cat >> .env <<'EOF'")]
    [InlineData("sed -i '' 's/a/b/' .env")]
    [InlineData("sed -i.bak 's/a/b/' .env")]
    [InlineData("sed --in-place 's/a/b/' .env")]
    [InlineData("ls | tee listing.txt")]
    [InlineData("find . -name '*.tmp' -delete")]
    [InlineData("find . -name '*.cs' -exec rm {} ;")]
    [InlineData("git checkout main")]
    [InlineData("git branch -D old")]
    [InlineData("git commit -m x")]
    [InlineData("docker compose up -d db")]
    [InlineData("docker exec db pg_isready")]
    [InlineData("dotnet build")]
    [InlineData("npm install")]
    [InlineData("grep foo src | xargs rm")]
    [InlineData("echo $(rm -rf x)")]
    [InlineData("env FOO=1 make")]
    [InlineData("sort -o out.txt in.txt")]
    [InlineData("python3 script.py")]
    [InlineData("echo 'x|y' > f.txt")]
    [InlineData("grep 'unbalanced src")]
    [InlineData("")]
    [InlineData(null)]
    public void NotReadOnly(string? command) => ReadOnlyCommand.IsReadOnly(command).Should().BeFalse();
}
