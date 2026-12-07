using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using WorkControl.Api.Domain;
using WorkControl.Api.Infrastructure;
using Xunit;

namespace WorkControl.Api.Tests;

public sealed class BootstrapIntegrityTests
{
    [Fact]
    public async Task Concurrent_bootstrap_creates_only_one_admin()
    {
        var path = Path.Combine(Path.GetTempPath(), $"workcontrol-bootstrap-race-{Guid.NewGuid():N}.db");
        try
        {
            var services = new ServiceCollection(); services.AddLogging();
            services.AddDbContext<WorkControlDbContext>(options => options.UseSqlite($"Data Source={path};Pooling=False"));
            services.AddIdentityCore<AppUser>().AddRoles<IdentityRole<Guid>>().AddEntityFrameworkStores<WorkControlDbContext>();
            await using var provider = services.BuildServiceProvider();
            await using (var scope = provider.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<WorkControlDbContext>().Database.EnsureCreatedAsync();
                Assert.True((await scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>()
                    .CreateAsync(new IdentityRole<Guid>(AppRoles.Admin))).Succeeded);
            }
            var results = await Task.WhenAll(
                Task.Run(() => DatabaseBootstrap.BootstrapAdminAsync(provider, "synthetic1@test.local", "Synthetic-password-123!")),
                Task.Run(() => DatabaseBootstrap.BootstrapAdminAsync(provider, "synthetic2@test.local", "Synthetic-password-123!")));
            Assert.Equal(new[] { 0, 2 }, results.Order().ToArray());
            await using var check = provider.CreateAsyncScope();
            var users = check.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
            var user = Assert.Single(await users.Users.ToListAsync());
            Assert.True(await users.IsInRoleAsync(user, AppRoles.Admin));
        }
        finally { foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix); }
    }

    [Fact]
    public async Task Missing_admin_role_never_leaves_a_user_without_admin_access()
    {
        var path = Path.Combine(Path.GetTempPath(), $"workcontrol-bootstrap-{Guid.NewGuid():N}.db");
        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<WorkControlDbContext>(options => options.UseSqlite($"Data Source={path};Pooling=False"));
            services.AddIdentityCore<AppUser>().AddRoles<IdentityRole<Guid>>().AddEntityFrameworkStores<WorkControlDbContext>();
            await using var provider = services.BuildServiceProvider();
            await using (var scope = provider.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<WorkControlDbContext>().Database.EnsureCreatedAsync();

            // Deliberately omit the ADMIN role to model a failed role setup.
            try { await DatabaseBootstrap.BootstrapAdminAsync(provider, "synthetic@test.local", "Synthetic-password-123!"); }
            catch (InvalidOperationException) { }
            await using (var check = provider.CreateAsyncScope())
            {
                var users = check.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
                Assert.Empty(await users.Users.ToListAsync());
                var roles = check.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
                Assert.True((await roles.CreateAsync(new IdentityRole<Guid>(AppRoles.Admin))).Succeeded);
            }
            Assert.Equal(0, await DatabaseBootstrap.BootstrapAdminAsync(provider, "synthetic@test.local", "Synthetic-password-123!"));
            await using var verify = provider.CreateAsyncScope();
            var manager = verify.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
            var user = await manager.FindByEmailAsync("synthetic@test.local");
            Assert.NotNull(user); Assert.True(await manager.IsInRoleAsync(user, AppRoles.Admin));
        }
        finally { foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix); }
    }
}
