using GentleBook.Api.Controllers;
using GentleBook.Api.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Security.Claims;
using Xunit;

namespace Gentle.Book.API.Tests;

public class ApiErrorMonitorTests
{
    private sealed class FakeTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 30, 10, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static (ApiErrorMonitor monitor, FakeTime time) Build()
    {
        var time = new FakeTime();
        var scopes = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        return (new ApiErrorMonitor(scopes, NullLogger<ApiErrorMonitor>.Instance, time), time);
    }

    [Theory]
    [InlineData("/api/bookings/3f2504e0-4f89-11d3-9a0c-0305e82c3301/status", "/api/bookings/{id}/status")]
    [InlineData("/api/invoices/12345/pdf", "/api/invoices/{n}/pdf")]
    [InlineData("/api/pass/abcdefghijklmnopqrstuvwxyz012345?x=geheim", "/api/pass/{token}")]
    [InlineData(null, "/")]
    public void NormalizePath_CollapsesIdsAndDropsQuery(string? path, string expected) =>
        Assert.Equal(expected, ApiErrorMonitor.NormalizePath(path));

    [Fact]
    public void SameSignature_AlertsOncePer30Minutes_ButEveryErrorIsListed()
    {
        var (m, time) = Build();
        var ex = new InvalidOperationException("kaputt");

        Assert.True(m.Record("GET", $"/api/bookings/{Guid.NewGuid()}", ex, "t1", null));
        Assert.False(m.Record("GET", $"/api/bookings/{Guid.NewGuid()}", ex, "t2", null));
        time.Now = time.Now.AddMinutes(29);
        Assert.False(m.Record("GET", $"/api/bookings/{Guid.NewGuid()}", ex, "t3", null));
        time.Now = time.Now.AddMinutes(2);
        Assert.True(m.Record("GET", $"/api/bookings/{Guid.NewGuid()}", ex, "t4", null));

        Assert.Equal(4, m.Recent().Count);
        Assert.Equal("t4", m.Recent()[0].TraceId); // newest first
        var sig = Assert.Single(m.Signatures());
        Assert.Equal(4, sig.Count);
    }

    [Fact]
    public void GlobalCap_LimitsAlertsPerHour()
    {
        var (m, time) = Build();
        var alerts = Enumerable.Range(0, 25).Count(i => m.Record("POST", $"/api/endpoint{i}x", new Exception("x"), $"t{i}", null));
        Assert.Equal(ApiErrorMonitor.MaxAlertsPerHour, alerts);
        time.Now = time.Now.AddHours(1);
        Assert.True(m.Record("POST", "/api/neu", new Exception("x"), "t", null));
    }

    [Fact]
    public void RecentList_IsBounded()
    {
        var (m, _) = Build();
        for (var i = 0; i < ApiErrorMonitor.MaxEntries + 30; i++)
            m.Record("GET", "/api/x", new Exception("x"), $"t{i}", null);
        Assert.Equal(ApiErrorMonitor.MaxEntries, m.Recent().Count);
    }

    [Fact]
    public void ErrorsEndpoint_IsSuperAdminOnly()
    {
        var (m, _) = Build();
        var controller = new SuperAdminSystemController(m)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Role, "TenantAdmin") }, "test")) } },
        };
        Assert.IsType<ForbidResult>(controller.GetErrors());
    }
}
