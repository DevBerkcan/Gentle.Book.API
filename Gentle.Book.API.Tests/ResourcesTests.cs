using Gentle.Book.API.Tests.TestSupport;
using GentleBook.Api.Data;
using GentleBook.Api.Data.Entities;
using GentleBook.Api.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Gentle.Book.API.Tests;

// Räume/Liegen + Partnermassage.
public class ResourcesTests
{
    private sealed record Spa(GentleBookDbContext Db, Tenant Tenant, Service Massage, Resource Room, Employee A, Employee B, Customer Customer);

    private static readonly DateOnly D = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(7));

    private static Spa Seed(int requiredStaff = 1, IndustryType industry = IndustryType.Massage)
    {
        var db = TestDbContextFactory.Create();
        var (tenant, _) = AgencyTenantFactory.Seed(db, SubscriptionPlan.Starter, industry, name: "Spa Ruhe");
        var category = new ServiceCategory { TenantId = tenant.Id, Name = "Massage" };
        var room = new Resource { TenantId = tenant.Id, Name = "Raum 1" };
        var massage = new Service { TenantId = tenant.Id, CategoryId = category.Id, Name = "Partnermassage 60", DurationMinutes = 60, Price = 140m, IsActive = true,
            ResourceIds = new() { room.Id }, RequiredStaff = requiredStaff };
        var a = new Employee { TenantId = tenant.Id, Name = "Anna", IsActive = true };
        var b = new Employee { TenantId = tenant.Id, Name = "Ben", IsActive = true };
        var customer = new Customer { TenantId = tenant.Id, FirstName = "Kim", LastName = "Kundin" };
        db.AddRange(category, room, massage, a, b, customer);
        foreach (var e in new[] { a, b })
            foreach (var day in Enum.GetValues<DayOfWeek>())
                db.EmployeeSchedules.Add(new EmployeeSchedule { TenantId = tenant.Id, EmployeeId = e.Id, DayOfWeek = day, IsWorkingDay = true, StartTime = new TimeOnly(8, 0), EndTime = new TimeOnly(20, 0) });
        db.BusinessHours.Add(new BusinessHours { TenantId = tenant.Id, DayOfWeek = D.DayOfWeek, IsOpen = true, OpenTime = new TimeOnly(9, 0), CloseTime = new TimeOnly(18, 0) });
        db.SaveChanges();
        return new Spa(db, tenant, massage, room, a, b, customer);
    }

    private static void Book(Spa s, Guid? employee, Guid? resource, Guid? second = null)
    {
        s.Db.Bookings.Add(new Booking { TenantId = s.Tenant.Id, CustomerId = s.Customer.Id, ServiceId = s.Massage.Id, EmployeeId = employee, ResourceId = resource,
            SecondEmployeeId = second, Status = BookingStatus.Confirmed, BookingDate = D, StartTime = new TimeOnly(10, 0), EndTime = new TimeOnly(11, 0) });
        s.Db.SaveChanges();
    }

    [Fact]
    public async Task Room_BusyWhenBooked_FreeOtherwise()
    {
        var s = Seed();
        Assert.Equal((true, s.Room.Id), await ResourceRules.FindFreeResourceAsync(s.Db, s.Tenant.Id, s.Massage, D, new TimeOnly(10, 0), new TimeOnly(11, 0)));
        Book(s, s.A.Id, s.Room.Id);
        var (needed, room) = await ResourceRules.FindFreeResourceAsync(s.Db, s.Tenant.Id, s.Massage, D, new TimeOnly(10, 30), new TimeOnly(11, 30));
        Assert.True(needed);
        Assert.Null(room);
        Assert.Equal(s.Room.Id, (await ResourceRules.FindFreeResourceAsync(s.Db, s.Tenant.Id, s.Massage, D, new TimeOnly(11, 0), new TimeOnly(12, 0))).ResourceId);
    }

    [Fact]
    public async Task Availability_SlotUnavailable_WhenOnlyTheRoomIsTaken()
    {
        var s = Seed();
        Book(s, s.B.Id, s.Room.Id); // Ben uses the only room 10–11
        var availability = new AvailabilityService(s.Db, NullLogger<AvailabilityService>.Instance, new TenantContext());
        var slots = (await availability.GetAvailableTimeSlotsAsync(s.Massage.Id, D, s.A.Id, null, s.Tenant.Slug)).AvailableSlots;
        Assert.False(slots.Single(x => x.StartTime == "10:00").IsAvailable); // Anna is free, the room is not
        Assert.True(slots.Single(x => x.StartTime == "12:00").IsAvailable);
    }

    [Fact]
    public async Task Partner_NeedsSecondFreePerson_WhoIsThenBusy()
    {
        var s = Seed(requiredStaff: 2);
        var (needed, primary, second) = await ResourceRules.FindStaffAsync(s.Db, s.Tenant.Id, s.Massage, D, new TimeOnly(10, 0), new TimeOnly(11, 0), s.A.Id);
        Assert.True(needed);
        Assert.Equal(s.A.Id, primary);
        Assert.Equal(s.B.Id, second);

        Book(s, s.A.Id, s.Room.Id, second: s.B.Id);
        // Ben is now busy as the second therapist → nobody left for another partner massage at 10:30.
        var availability = new AvailabilityService(s.Db, NullLogger<AvailabilityService>.Instance, new TenantContext());
        Assert.False(await availability.IsTimeSlotAvailableForEmployeeAsync(D, new TimeOnly(10, 30), new TimeOnly(11, 30), s.B.Id, s.Tenant.Id));
        var again = await ResourceRules.FindStaffAsync(s.Db, s.Tenant.Id, s.Massage, D, new TimeOnly(12, 0), new TimeOnly(13, 0), null);
        Assert.NotNull(again.Primary);
        Assert.NotNull(again.Second);
    }

    [Fact]
    public async Task OtherIndustry_RulesDoNotApply()
    {
        var s = Seed(requiredStaff: 2, industry: IndustryType.Hairdresser);
        Assert.False(await ResourceRules.NeedsCheckAsync(s.Db, s.Tenant.Id, s.Massage));
        Assert.Equal((false, (Guid?)null), await ResourceRules.FindFreeResourceAsync(s.Db, s.Tenant.Id, s.Massage, D, new TimeOnly(10, 0), new TimeOnly(11, 0)));
    }
}
