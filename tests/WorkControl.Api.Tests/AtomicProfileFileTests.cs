using System.Text;
using WorkControl.Agent;
using WorkControl.OneClick;
using Xunit;

namespace WorkControl.Api.Tests;

public sealed class AtomicProfileFileTests
{
    [Theory]
    [InlineData(".agent-settings.json.00000000000000000000000000000001.tmp", true)]
    [InlineData(".agent-credential.bin.00000000000000000000000000000001.tmp", true)]
    [InlineData(".agent-registration.pending.00000000000000000000000000000001.tmp", true)]
    [InlineData(".agent-settings.json.not-a-guid.tmp", false)]
    [InlineData(".agent-settings.json.00000000000000000000000000000001.txt", false)]
    [InlineData(".other.00000000000000000000000000000001.tmp", false)]
    [InlineData("agent-settings.json", false)]
    public void Only_known_profile_temporary_file_names_are_recognized(string name, bool expected) =>
        Assert.Equal(expected, ProfileTemporaryFile.IsOwned(name));

    [Fact]
    public void Replaces_profile_bytes_and_cleans_temporary_file()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"workcontrol-profile-{Guid.NewGuid():N}");
        var path = Path.Combine(directory, "synthetic.json");
        try
        {
            AtomicProfileFile.Write(path, Encoding.UTF8.GetBytes("before"));
            AtomicProfileFile.Write(path, Encoding.UTF8.GetBytes("after"));
            Assert.Equal("after", File.ReadAllText(path));
            Assert.Single(Directory.GetFiles(directory));
        }
        finally { if (File.Exists(path)) File.Delete(path); if (Directory.Exists(directory)) Directory.Delete(directory); }
    }

    [Fact]
    public void Create_only_does_not_replace_existing_profile()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"workcontrol-profile-{Guid.NewGuid():N}");
        var path = Path.Combine(directory, "synthetic.json");
        try
        {
            AtomicProfileFile.Write(path, Encoding.UTF8.GetBytes("before"), overwrite: false);
            Assert.Throws<IOException>(() => AtomicProfileFile.Write(path, Encoding.UTF8.GetBytes("after"), overwrite: false));
            Assert.Equal("before", File.ReadAllText(path));
            Assert.Single(Directory.GetFiles(directory));
        }
        finally { if (File.Exists(path)) File.Delete(path); if (Directory.Exists(directory)) Directory.Delete(directory); }
    }

    [Fact]
    public void Locked_destination_preserves_previous_file_and_cleans_temporary_file()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"workcontrol-profile-{Guid.NewGuid():N}");
        var path = Path.Combine(directory, "synthetic.json");
        try
        {
            AtomicProfileFile.Write(path, Encoding.UTF8.GetBytes("before"));
            using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var error = Record.Exception(() => AtomicProfileFile.Write(path, Encoding.UTF8.GetBytes("after")));
                Assert.True(error is IOException or UnauthorizedAccessException, $"Unexpected result: {error}");
            }
            Assert.Equal("before", File.ReadAllText(path));
            Assert.Single(Directory.GetFiles(directory));
        }
        finally { if (File.Exists(path)) File.Delete(path); if (Directory.Exists(directory)) Directory.Delete(directory); }
    }
}
