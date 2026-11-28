using GentleBook.Api.Data.Entities;
using System.Text.Json;
using Xunit;

namespace Gentle.Book.API.Tests;

// Found in the live test (2026-11-28): GET api/superadmin/tenants/{id} returns the Tenant entity
// incl. Users — and with it every TenantAdmin's bcrypt PasswordHash. Hashes must never leave the API.
public class PasswordHashSerializationTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Fact]
    public void TenantWithUsers_SerializesWithoutPasswordHash()
    {
        var tenant = new Tenant { Name = "Studio", Slug = "studio" };
        tenant.Users.Add(new PlatformUser { Email = "admin@studio.de", PasswordHash = "$2a$12$secret-hash", FirstName = "A", LastName = "B" });

        var json = JsonSerializer.Serialize(tenant, Web);

        Assert.Contains("admin@studio.de", json);
        Assert.DoesNotContain("passwordHash", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret-hash", json);
    }

    [Fact]
    public void Employee_SerializesWithoutPasswordHash()
    {
        var json = JsonSerializer.Serialize(new Employee { Name = "Mia", Username = "mia", PasswordHash = "$2a$12$secret-hash" }, Web);

        Assert.Contains("mia", json);
        Assert.DoesNotContain("secret-hash", json);
    }
}
