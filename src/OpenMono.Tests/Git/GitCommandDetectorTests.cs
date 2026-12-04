using FluentAssertions;
using OpenMono.Cli.Git;

namespace OpenMono.Tests.Git;

public class GitCommandDetectorTests
{
    [Theory]
    // Non-git commands never need the git auth pause.
    [InlineData("dotnet build")]
    [InlineData("dotnet test")]
    [InlineData("npm test")]
    [InlineData("ls -la")]
    [InlineData("cat file.txt")]
    // Local-only git never needs it.
    [InlineData("git status")]
    [InlineData("git add .")]
    [InlineData("git commit -m 'message'")]
    [InlineData("git log --oneline")]
    [InlineData("git diff HEAD")]
    [InlineData("git branch")]
    [InlineData("git checkout main")]
    [InlineData("git switch -c feature")]
    [InlineData("git stash")]
    [InlineData("git merge feature")]
    [InlineData("git rebase main")]
    [InlineData("git remote -v")]
    [InlineData("git tag v1.0")]
    [InlineData("git show HEAD")]
    [InlineData("git blame file.txt")]
    // request-pull only formats a summary locally; no network/credentials.
    [InlineData("git request-pull main git@github.com:o/r.git")]
    // Empty / bare.
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("git")]
    [InlineData("git --version")]
    [InlineData("git --help")]
    public void DoesNotRequireAuth(string command)
    {
        GitCommandDetector.CommandMayRequireGitAuth(command)
            .Should().BeFalse($"expected no git auth for: {command}");
    }

    [Theory]
    // Network git subcommands need it.
    [InlineData("git push")]
    [InlineData("git push origin main")]
    [InlineData("git pull")]
    [InlineData("git pull --rebase")]
    [InlineData("git fetch")]
    [InlineData("git fetch --all")]
    [InlineData("git clone git@github.com:owner/repo.git")]
    [InlineData("git clone https://github.com/owner/repo.git")]
    [InlineData("git ls-remote origin")]
    [InlineData("git submodule update --init --recursive")]
    [InlineData("git archive --remote=git@host:/path repo")]
    [InlineData("git credential fill")]
    // git remote add/set-url with a remote URL records an auth-requiring remote.
    [InlineData("git remote add origin git@github.com:o/r.git")]
    [InlineData("git remote set-url origin https://github.com/o/r.git")]
    // Chains / pipelines / wrappers.
    [InlineData("cd /tmp && git push")]
    [InlineData("git status && git push origin main")]
    [InlineData("git add . ; git push")]
    [InlineData("timeout 30 git push")]
    [InlineData("sudo git push")]
    [InlineData("env GIT_SSH_COMMAND=ssh git push")]
    [InlineData("git -c http.sslVerify=false push")]
    // Unknown git plumbing → conservative: assume auth.
    [InlineData("git weird-plumbing-thing")]
    public void RequiresAuth(string command)
    {
        GitCommandDetector.CommandMayRequireGitAuth(command)
            .Should().BeTrue($"expected git auth for: {command}");
    }
}
