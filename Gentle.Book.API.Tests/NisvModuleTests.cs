using Gentle.Book.API.Tests.TestSupport;
using GentleBook.Api.Configuration;
using GentleBook.Api.Controllers;
using GentleBook.Api.Data;
using GentleBook.Api.Data.Entities;
using GentleBook.Api.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Gentle.Book.API.Tests;

// NiSV-Modul: gate (Beauty + Pro/Agency/Trial, switched on by the studio), the booking rule
// "only staff with valid Fachkunde", immutable protocols with the 10-year retention, and the
// deletion paths (customer erasure keeps protocols, merge moves them, tenant purge removes them).
public class NisvModuleTests
{
    private sealed record Studio(string DbName, Tenant Tenant, Service Service, Customer Customer, Employee Employee);

    private static Studio Seed(SubscriptionPlan plan = SubscriptionPlan.Professional, IndustryType industry = IndustryType.Beauty,
        bool enabled = true, string? dbName = null)
    {
        dbName ??= Guid.NewGuid().ToString();
        using var db = TestDbContextFactory.Create(dbName);
        var (tenant, _) = AgencyTenantFactory.Seed(db, plan, industry, name: "Laserstudio " + Guid.NewGuid().ToString()[..6]);
        db.TenantSettings.Add(new TenantSettings { TenantId = tenant.Id, CompanyName = tenant.Name, TimeZone = "Europe/Berlin", NisvEnabled = enabled });
        var service = new Service { TenantId = tenant.Id, Name = "Laser Achseln", DurationMinutes = 30, Price = 80m, IsActive = true, NisvTechnology = NisvTechnology.LaserIpl };
        var customer = new Customer { TenantId = tenant.Id, FirstName = "Lena", LastName = "Kunde", Email = $"lena-{Guid.NewGuid():N}@example.de" };
        var employee = new Employee { TenantId = tenant.Id, Name = "Mia Anwenderin", IsActive = true };
        db.AddRange(service, customer, employee);
        db.SaveChanges();
        return new Studio(dbName, tenant, service, customer, employee);
    }

    private static GentleBookDbContext Db(Studio s, string role = "TenantAdmin")
    {
        var ctx = new TenantContext();
        ctx.Set(s.Tenant.Id, s.Tenant.Slug, isSuperAdmin: false, role: role);
        return new GentleBookDbContext(new DbContextOptionsBuilder<GentleBookDbContext>().UseInMemoryDatabase(s.DbName).Options, ctx);
    }

    private static NisvController Controller(GentleBookDbContext db, Guid tenantId, string role = "TenantAdmin")
    {
        var ctx = new TenantContext();
        ctx.Set(tenantId, "t", isSuperAdmin: false, role: role);
        var user = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(new[]
        {
            new System.Security.Claims.Claim("sub", Guid.NewGuid().ToString()),
            new System.Security.Claims.Claim("role", role),
            new System.Security.Claims.Claim("tenantId", tenantId.ToString()),
        }, "TestAuth"));
        var http = new DefaultHttpContext { User = user };
        var audit = new AuditService(db, new HttpContextAccessor { HttpContext = http }, NullLogger<AuditService>.Instance);
        return new NisvController(db, ctx, audit) { ControllerContext = new ControllerContext { HttpContext = http } };
    }

    private static void AddQualification(GentleBookDbContext db, Studio s, DateOnly certifiedOn, NisvTechnology tech = NisvTechnology.LaserIpl)
    {
        db.NisvQualifications.Add(new NisvQualification
        {
            TenantId = s.Tenant.Id, EmployeeId = s.Employee.Id, Technology = tech,
            CertifiedOn = certifiedOn, ValidUntil = NisvGate.DefaultValidUntil(certifiedOn),
        });
        db.SaveChanges();
    }

    private static CreateConsultationDto ValidConsultation(Studio s, bool consent = true) => new(
        s.Customer.Id, "LaserIpl", s.Service.Id, s.Employee.Id, null, "1990-04-12",
        true, true, true, "6 Sitzungen Achseln im Abstand von 6 Wochen", false, null,
        "Keine Medikamente, keine Bräune", null, consent, "Lena Kunde", "data:image/png;base64,iVBORw0KGgo=");

    private static CreateTreatmentRecordDto ValidTreatment(Studio s, bool deviceCheck = true) => new(
        s.Customer.Id, "LaserIpl", null, s.Service.Id, s.Employee.Id, null, null,
        "Achseln", "II", "755 nm, 18 J/cm², 3 ms", deviceCheck, true, false, "leichte Rötung", null);

    private static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow);

    // ── Gate ─────────────────────────────────────────────────────

    [Theory]
    [InlineData(SubscriptionPlan.Professional, IndustryType.Beauty, true)]
    [InlineData(SubscriptionPlan.Agency, IndustryType.Beauty, true)]
    [InlineData(SubscriptionPlan.Trial, IndustryType.Beauty, true)]
    [InlineData(SubscriptionPlan.Starter, IndustryType.Beauty, false)]
    [InlineData(SubscriptionPlan.Professional, IndustryType.Hairdresser, false)]
    [InlineData(SubscriptionPlan.Agency, IndustryType.Nail, false)]
    public async Task Enable_OnlyForBeautyOnProPlans(SubscriptionPlan plan, IndustryType industry, bool allowed)
    {
        var s = Seed(plan, industry, enabled: false);
        using var db = Db(s);
        var result = await Controller(db, s.Tenant.Id).UpdateSettings(new UpdateNisvSettingsDto(true));

        if (allowed)
        {
            Assert.IsType<OkObjectResult>(result);
            Assert.True(await NisvRules.IsEnabledAsync(db, s.Tenant.Id));
        }
        else
        {
            Assert.IsType<BadRequestObjectResult>(result);
            Assert.False(await NisvRules.IsEnabledAsync(db, s.Tenant.Id));
        }
    }

    [Fact]
    public async Task Toggle_IsOwnerOnly_LocationAdminForbidden()
    {
        var s = Seed(enabled: false);
        using var db = Db(s, "LocationAdmin");
        var result = await Controller(db, s.Tenant.Id, "LocationAdmin").UpdateSettings(new UpdateNisvSettingsDto(true));
        Assert.IsType<ForbidResult>(result);
    }

    [Fact]
    public async Task Writes_Rejected_WhenModuleSwitchedOff()
    {
        var s = Seed(enabled: false);
        using var db = Db(s);
        var result = await Controller(db, s.Tenant.Id).CreateQualification(
            new SaveQualificationDto(s.Employee.Id, "LaserIpl", "2025-01-10", null, "TÜV", null, null));
        Assert.IsType<ConflictObjectResult>(result);
    }

    [Fact]
    public async Task Downgrade_KeepsModuleOffForWrites_ButStatusReportsUnavailable()
    {
        var s = Seed(SubscriptionPlan.Starter, enabled: true); // switched on earlier, then downgraded
        using var db = Db(s);
        Assert.False(await NisvRules.IsEnabledAsync(db, s.Tenant.Id));
        var result = await Controller(db, s.Tenant.Id).CreateQualification(
            new SaveQualificationDto(s.Employee.Id, "LaserIpl", "2025-01-10", null, null, null, null));
        Assert.Equal(402, Assert.IsType<ObjectResult>(result).StatusCode);
    }

    // ── Fachkunde ────────────────────────────────────────────────

    [Fact]
    public async Task Qualification_DefaultsToFiveYearsValidity()
    {
        var s = Seed();
        using var db = Db(s);
        await Controller(db, s.Tenant.Id).CreateQualification(
            new SaveQualificationDto(s.Employee.Id, "LaserIpl", "2024-03-01", null, "Zertifizierungsstelle X", "NISV-123", null));
        var q = await db.NisvQualifications.SingleAsync();
        Assert.Equal(new DateOnly(2029, 3, 1), q.ValidUntil);
    }

    [Fact]
    public async Task Qualification_InFuture_Rejected()
    {
        var s = Seed();
        using var db = Db(s);
        var result = await Controller(db, s.Tenant.Id).CreateQualification(
            new SaveQualificationDto(s.Employee.Id, "LaserIpl", Today.AddDays(3).ToString("yyyy-MM-dd"), null, null, null, null));
        Assert.IsType<BadRequestObjectResult>(result);
    }

    // ── Booking rule ─────────────────────────────────────────────

    [Fact]
    public async Task Booking_WithUnqualifiedEmployee_Rejected_QualifiedAllowed()
    {
        var s = Seed();
        using var db = Db(s);
        var bookingDate = Today.AddDays(7);

        Assert.NotNull(await NisvRules.ValidateEmployeeForBookingAsync(db, s.Tenant.Id, s.Service, s.Employee.Id, bookingDate));

        AddQualification(db, s, Today.AddYears(-1));
        Assert.Null(await NisvRules.ValidateEmployeeForBookingAsync(db, s.Tenant.Id, s.Service, s.Employee.Id, bookingDate));
    }

    [Fact]
    public async Task Booking_AfterQualificationExpired_Rejected()
    {
        var s = Seed();
        using var db = Db(s);
        AddQualification(db, s, Today.AddYears(-5).AddDays(3)); // expires in 3 days
        Assert.Null(await NisvRules.ValidateEmployeeForBookingAsync(db, s.Tenant.Id, s.Service, s.Employee.Id, Today.AddDays(1)));
        Assert.NotNull(await NisvRules.ValidateEmployeeForBookingAsync(db, s.Tenant.Id, s.Service, s.Employee.Id, Today.AddDays(10)));
    }

    [Fact]
    public async Task Booking_QualificationForOtherTechnology_DoesNotCount()
    {
        var s = Seed();
        using var db = Db(s);
        AddQualification(db, s, Today.AddYears(-1), NisvTechnology.HighFrequency);
        Assert.NotNull(await NisvRules.ValidateEmployeeForBookingAsync(db, s.Tenant.Id, s.Service, s.Employee.Id, Today.AddDays(1)));
    }

    [Fact]
    public async Task Booking_NotEnforced_WhenModuleOff_OrNoEmployee_OrNonNisvService()
    {
        var off = Seed(enabled: false);
        using (var db = Db(off))
            Assert.Null(await NisvRules.ValidateEmployeeForBookingAsync(db, off.Tenant.Id, off.Service, off.Employee.Id, Today.AddDays(1)));

        var on = Seed();
        using (var db = Db(on))
        {
            Assert.Null(await NisvRules.ValidateEmployeeForBookingAsync(db, on.Tenant.Id, on.Service, null, Today.AddDays(1)));
            var plain = new Service { TenantId = on.Tenant.Id, Name = "Wimpern", NisvTechnology = null };
            Assert.Null(await NisvRules.ValidateEmployeeForBookingAsync(db, on.Tenant.Id, plain, on.Employee.Id, Today.AddDays(1)));
        }
    }

    // ── Beratungsprotokoll ───────────────────────────────────────

    [Fact]
    public async Task Consultation_WithoutConsent_Rejected()
    {
        var s = Seed();
        using var db = Db(s);
        var result = await Controller(db, s.Tenant.Id).CreateConsultation(ValidConsultation(s, consent: false));
        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Empty(db.NisvConsultations);
    }

    [Fact]
    public async Task Consultation_MissingAufklaerungTopic_Rejected()
    {
        var s = Seed();
        using var db = Db(s);
        var dto = ValidConsultation(s) with { ExplainedRisks = false };
        Assert.IsType<BadRequestObjectResult>(await Controller(db, s.Tenant.Id).CreateConsultation(dto));
    }

    [Fact]
    public async Task Consultation_StoresSnapshots_AndTenYearRetentionToYearEnd()
    {
        var s = Seed();
        using var db = Db(s);
        Assert.IsType<OkObjectResult>(await Controller(db, s.Tenant.Id).CreateConsultation(ValidConsultation(s)));

        var c = await db.NisvConsultations.SingleAsync();
        Assert.Equal("Lena Kunde", c.CustomerName);
        Assert.Equal("Mia Anwenderin", c.ConsultantName);
        Assert.Equal("Laser Achseln", c.ServiceName);
        Assert.Equal(new DateOnly(c.ConsultedAt.Year + 10, 12, 31), c.DeleteAfter);
    }

    [Fact]
    public async Task Consultation_InvalidSignature_Rejected()
    {
        var s = Seed();
        using var db = Db(s);
        var dto = ValidConsultation(s) with { SignatureDataUrl = "javascript:alert(1)" };
        Assert.IsType<BadRequestObjectResult>(await Controller(db, s.Tenant.Id).CreateConsultation(dto));
    }

    // ── Behandlungsprotokoll ─────────────────────────────────────

    [Fact]
    public async Task Treatment_RequiresConsultation_QualifiedOperator_AndDeviceCheck()
    {
        var s = Seed();
        using var db = Db(s);
        var controller = Controller(db, s.Tenant.Id);

        Assert.IsType<ConflictObjectResult>(await controller.CreateTreatment(ValidTreatment(s)));     // no consultation

        await controller.CreateConsultation(ValidConsultation(s));
        Assert.IsType<BadRequestObjectResult>(await controller.CreateTreatment(ValidTreatment(s)));   // no Fachkunde

        AddQualification(db, s, Today.AddYears(-1));
        Assert.IsType<BadRequestObjectResult>(await controller.CreateTreatment(ValidTreatment(s, deviceCheck: false)));

        Assert.IsType<OkObjectResult>(await controller.CreateTreatment(ValidTreatment(s)));
        var r = await db.NisvTreatmentRecords.SingleAsync();
        Assert.Equal("Mia Anwenderin", r.OperatorName);
        Assert.NotNull(r.ConsultationId);
    }

    [Fact]
    public async Task VoidedConsultation_NoLongerCountsForTreatment()
    {
        var s = Seed();
        using var db = Db(s);
        var controller = Controller(db, s.Tenant.Id);
        AddQualification(db, s, Today.AddYears(-1));
        await controller.CreateConsultation(ValidConsultation(s));
        var id = (await db.NisvConsultations.SingleAsync()).Id;

        Assert.IsType<BadRequestObjectResult>(await controller.VoidConsultation(id, new VoidProtocolDto(" ")));
        Assert.IsType<OkObjectResult>(await controller.VoidConsultation(id, new VoidProtocolDto("Falsche Kundin")));
        Assert.IsType<ConflictObjectResult>(await controller.VoidConsultation(id, new VoidProtocolDto("nochmal")));
        Assert.IsType<ConflictObjectResult>(await controller.CreateTreatment(ValidTreatment(s)));
        Assert.Single(db.NisvConsultations); // voided, never deleted
    }

    [Fact]
    public async Task Device_WithLogEntries_CannotBeDeleted()
    {
        var s = Seed();
        using var db = Db(s);
        var controller = Controller(db, s.Tenant.Id);
        await controller.CreateDevice(new SaveDeviceDto("LaserIpl", "Diodenlaser 1", "Hersteller", "D-800", "SN1", null, "2025-01-01", null, null, null));
        var device = await db.NisvDevices.SingleAsync();
        Assert.IsType<BadRequestObjectResult>(await controller.AddDeviceLogEntry(device.Id,
            new CreateDeviceLogEntryDto("Briefing", "2025-01-02", "Einweisung durch Hersteller", "Hersteller GmbH", null)));
        Assert.IsType<OkObjectResult>(await controller.AddDeviceLogEntry(device.Id,
            new CreateDeviceLogEntryDto("Briefing", "2025-01-02", "Einweisung durch Hersteller", "Hersteller GmbH", s.Employee.Id)));
        Assert.IsType<ConflictObjectResult>(await controller.DeleteDevice(device.Id));
    }

    // ── Tenant isolation ─────────────────────────────────────────

    [Fact]
    public async Task OtherStudio_CannotReadProtocols()
    {
        var dbName = Guid.NewGuid().ToString();
        var a = Seed(dbName: dbName);
        var b = Seed(dbName: dbName);
        using (var db = Db(a))
            await Controller(db, a.Tenant.Id).CreateConsultation(ValidConsultation(a));

        using var dbB = Db(b);
        Assert.IsType<NotFoundObjectResult>(await Controller(dbB, b.Tenant.Id).GetCustomerProtocols(a.Customer.Id));
        var consultationId = (await TestDbContextFactory.Create(dbName).NisvConsultations.SingleAsync()).Id;
        Assert.IsType<NotFoundObjectResult>(await Controller(dbB, b.Tenant.Id).GetConsultation(consultationId));
    }

    // ── Retention + deletion paths ───────────────────────────────

    [Fact]
    public async Task Retention_DeletesOnlyExpiredProtocols()
    {
        var s = Seed();
        using var db = Db(s);
        db.NisvConsultations.AddRange(
            new NisvConsultation { TenantId = s.Tenant.Id, CustomerId = s.Customer.Id, CustomerName = "A", ConsultantName = "X", TreatmentPlan = "p", ConsentSignerName = "A", DeleteAfter = new DateOnly(2025, 12, 31) },
            new NisvConsultation { TenantId = s.Tenant.Id, CustomerId = s.Customer.Id, CustomerName = "B", ConsultantName = "X", TreatmentPlan = "p", ConsentSignerName = "B", DeleteAfter = new DateOnly(2026, 12, 31) });
        await db.SaveChangesAsync();

        var (consultations, _) = await NisvRetentionService.DeleteExpiredAsync(db, new DateOnly(2026, 1, 1));
        Assert.Equal(1, consultations);
        Assert.Equal("B", (await db.NisvConsultations.SingleAsync()).CustomerName);

        // Still kept on its last day, gone the day after.
        Assert.Equal(0, (await NisvRetentionService.DeleteExpiredAsync(db, new DateOnly(2026, 12, 31))).Consultations);
        Assert.Equal(1, (await NisvRetentionService.DeleteExpiredAsync(db, new DateOnly(2027, 1, 1))).Consultations);
    }

    [Fact]
    public async Task CustomerMerge_MovesProtocols_KeepsDocumentedName()
    {
        var s = Seed();
        using var db = Db(s);
        await Controller(db, s.Tenant.Id).CreateConsultation(ValidConsultation(s));
        var keep = new Customer { TenantId = s.Tenant.Id, FirstName = "Lena", LastName = "Kunde-Neu", Email = $"keep-{Guid.NewGuid():N}@example.de" };
        db.Customers.Add(keep);
        await db.SaveChangesAsync();

        await CustomerMergeRules.MergeAsync(db, s.Tenant.Id, keep.Id, s.Customer.Id);

        var c = await db.NisvConsultations.SingleAsync();
        Assert.Equal(keep.Id, c.CustomerId);
        Assert.Equal("Lena Kunde", c.CustomerName);
    }

    [Fact]
    public async Task TenantPurge_RemovesAllNisvData()
    {
        var s = Seed();
        using (var db = Db(s))
        {
            var controller = Controller(db, s.Tenant.Id);
            AddQualification(db, s, Today.AddYears(-1));
            await controller.CreateConsultation(ValidConsultation(s));
            await controller.CreateTreatment(ValidTreatment(s));
            await controller.CreateDevice(new SaveDeviceDto("LaserIpl", "Laser", null, null, null, null, null, null, null, null));
        }

        var services = new ServiceCollection();
        services.AddDbContext<GentleBookDbContext>(o => o.UseInMemoryDatabase(s.DbName));
        services.AddSingleton<IWebHostEnvironment>(new FakeWebHostEnvironment());
        services.AddLogging();
        using var provider = services.BuildServiceProvider();
        var subscriptionService = new SubscriptionService(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<SubscriptionService>.Instance);

        Assert.True(await subscriptionService.PurgeTenantDataOnDemandAsync(s.Tenant.Id));

        using var check = TestDbContextFactory.Create(s.DbName);
        Assert.Empty(check.NisvConsultations.IgnoreQueryFilters());
        Assert.Empty(check.NisvTreatmentRecords.IgnoreQueryFilters());
        Assert.Empty(check.NisvQualifications.IgnoreQueryFilters());
        Assert.Empty(check.NisvDevices.IgnoreQueryFilters());
    }

    [Fact]
    public void PhysicianOnlyHint_FlagsTattooRemoval()
    {
        Assert.True(NisvGate.LooksPhysicianOnly("Tattooentfernung Laser"));
        Assert.True(NisvGate.LooksPhysicianOnly("Besenreiser Behandlung"));
        Assert.False(NisvGate.LooksPhysicianOnly("Laser Haarentfernung Achseln"));
    }
}
