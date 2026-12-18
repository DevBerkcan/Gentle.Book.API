using System.Data;
using GentleBook.Api.Data;
using GentleBook.Api.Data.Entities;
using GentleBook.Api.DTOs;
using Microsoft.EntityFrameworkCore;

namespace GentleBook.Api.Services;

public class ManualBookingService
{
    private readonly GentleBookDbContext _context;
    private readonly ILogger<ManualBookingService> _logger;
    private readonly EmailService _emailService;
    private readonly ITenantContext _tenantContext;
    private readonly VoucherService _voucherService;

    public ManualBookingService(
        GentleBookDbContext context,
        ILogger<ManualBookingService> logger,
        EmailService emailService,
        ITenantContext tenantContext,
        VoucherService voucherService)
    {
        _context = context;
        _logger = logger;
        _emailService = emailService;
        _tenantContext = tenantContext;
        _voucherService = voucherService;
    }

    public async Task<ManualBookingResponseDto> CreateManualBookingAsync(CreateManualBookingDto dto)
    {
        var tenantId = _tenantContext.TenantId
            ?? throw new InvalidOperationException("TenantId fehlt");

        // Validate required fields
        if (string.IsNullOrWhiteSpace(dto.FirstName))
            throw new ArgumentException("Vorname ist erforderlich");

        if (string.IsNullOrWhiteSpace(dto.LastName))
            throw new ArgumentException("Nachname ist erforderlich");

        // Validate service
        var service = await _context.Services
            .FirstOrDefaultAsync(s => s.Id == dto.ServiceId && s.IsActive);

        if (service == null)
            throw new ArgumentException("Service nicht gefunden oder inaktiv");

        // Parse date and time
        if (!DateOnly.TryParse(dto.BookingDate, out var bookingDate))
            throw new ArgumentException("Ungültiges Datumsformat");

        if (!TimeOnly.TryParse(dto.StartTime, out var startTime))
            throw new ArgumentException("Ungültiges Zeitformat");

        var (hairLength, hairLengthError) = await HairLengthRules.ForBookingAsync(_context, tenantId, service, dto.HairLength);
        if (hairLengthError != null) throw new InvalidOperationException(hairLengthError);
        var (durationMinutes, bookingPrice) = HairLengthRules.Resolve(service, hairLength);
        var endTime = startTime.AddMinutes(durationMinutes);

        // Plan limit: bookings per calendar month (same enforcement as public bookings)
        var subscription = await _context.Subscriptions.FirstOrDefaultAsync(s => s.TenantId == tenantId);
        var planLimits = GentleBook.Api.Configuration.PlanLimits.Get(subscription?.Plan ?? SubscriptionPlan.Trial);
        if (!GentleBook.Api.Configuration.PlanLimits.IsUnlimited(planLimits.MaxBookingsPerMonth))
        {
            var monthStart = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);
            var monthCount = await _context.Bookings.CountAsync(b =>
                b.TenantId == tenantId &&
                b.CreatedAt >= monthStart &&
                b.Status != BookingStatus.Cancelled);
            if (monthCount >= planLimits.MaxBookingsPerMonth)
                throw new InvalidOperationException(
                    $"Ihr Plan erlaubt maximal {planLimits.MaxBookingsPerMonth} Buchungen pro Monat. Bitte upgraden Sie Ihren Plan.");
        }

        // NiSV: a NiSV treatment may only be booked with staff holding a valid Fachkunde.
        var nisvError = await NisvRules.ValidateEmployeeForBookingAsync(_context, tenantId, service, dto.EmployeeId, bookingDate);
        if (nisvError != null)
            throw new InvalidOperationException(nisvError);

        // Check slot availability inside a serializable transaction to prevent race conditions
        // against concurrent public/manual bookings for the same slot (same pattern as
        // BookingService.CreateBookingAsync).
        await using var tx = await _context.Database.BeginTransactionAsync(IsolationLevel.Serializable);

        var isReservedForWaitlist = await _context.WaitlistEntries.AnyAsync(w =>
            w.TenantId == tenantId &&
            w.ServiceId == dto.ServiceId &&
            w.PreferredDate == bookingDate &&
            w.ReservedEmployeeId == dto.EmployeeId &&
            w.ReservedStartTime == startTime &&
            w.Status == WaitlistStatus.Notified &&
            w.ReservationExpiresAt > DateTime.UtcNow);
        if (isReservedForWaitlist)
            throw new InvalidOperationException(
                "Dieser Zeitslot ist momentan für einen Wartelistenkunden reserviert.");

        var isAvailable = await IsSlotAvailableAsync(tenantId, bookingDate, startTime, endTime, dto.EmployeeId);
        if (!isAvailable)
            throw new InvalidOperationException("Dieser Zeitslot ist nicht verfügbar");

        // Rooms / beds and Partnermassage (ResourceRules) — hard constraints, also for admins.
        var (roomNeeded, resourceId) = await ResourceRules.FindFreeResourceAsync(_context, tenantId, service, bookingDate, startTime, endTime);
        var (staffNeeded, primaryStaff, secondStaff) = await ResourceRules.FindStaffAsync(_context, tenantId, service, bookingDate, startTime, endTime, dto.EmployeeId);
        var resourceError = ResourceRules.MissingMessage(roomNeeded, resourceId, staffNeeded, secondStaff);
        if (resourceError != null) throw new InvalidOperationException(resourceError);

        // Resolve optional employee
        Employee? employee = null;
        if (dto.EmployeeId.HasValue)
        {
            employee = await _context.Employees
                .FirstOrDefaultAsync(e => e.Id == dto.EmployeeId.Value && e.IsActive);
        }

        // Find or create customer (with employee assignment). Booking a package session always
        // books for the package's own customer — the package (tenant-filtered) is the authority,
        // not the typed name/email.
        TreatmentPackage? package = null;
        Customer customer;
        if (dto.TreatmentPackageId is { } packageId)
        {
            if (!await TreatmentPackageRules.IsEnabledForTenantAsync(_context, tenantId))
                throw new InvalidOperationException("Behandlungspakete sind in Ihrem Tarif nicht enthalten.");
            package = await _context.TreatmentPackages.FirstOrDefaultAsync(p => p.Id == packageId && p.TenantId == tenantId)
                ?? throw new ArgumentException("Behandlungspaket nicht gefunden");
            var packageError = await TreatmentPackageRules.ValidateAssignmentAsync(
                _context, package, package.CustomerId, service.Id, excludeBookingId: null);
            if (packageError != null) throw new InvalidOperationException(packageError);
            customer = await _context.Customers.FirstAsync(c => c.Id == package.CustomerId);
        }
        else
        {
            customer = await FindOrCreateCustomerForManualBookingAsync(dto, dto.EmployeeId);
        }

        // Beauty: minimum interval between treatments — admins may book anyway (e.g. a touch-up).
        if (!dto.OverrideMinInterval)
        {
            var intervalError = await MinIntervalRules.ValidateAsync(_context, tenantId, service, customer.Id, bookingDate);
            if (intervalError != null) throw new MinIntervalViolationException(intervalError);
            var followUpError = await FollowUpRules.ValidateAsync(_context, tenantId, service, customer.Id, bookingDate);
            if (followUpError != null) throw new FollowUpViolationException(followUpError);
        }

        // Create booking
        var booking = new Booking
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            CustomerId = customer.Id,
            ServiceId = service.Id,
            EmployeeId = employee?.Id,
            BookingDate = bookingDate,
            StartTime = startTime,
            EndTime = endTime,
            Status = BookingStatus.Confirmed, // Auto-confirm for manual bookings
            CustomerNotes = dto.CustomerNotes,
            TreatmentPackageId = package?.Id,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        booking.HairLength = hairLength;
        if (bookingPrice != service.Price) booking.PriceOverride = bookingPrice;
        booking.ResourceId = resourceId;
        booking.SecondEmployeeId = secondStaff;
        if (staffNeeded && booking.EmployeeId == null) booking.EmployeeId = primaryStaff;
        _context.Bookings.Add(booking);

        // Update customer stats. LastVisit means "the customer was actually here" — a manual
        // booking staff create for a future date must not overwrite it before the appointment
        // has happened (see the matching fix/comment in BookingService.CreateBookingAsync).
        customer.TotalBookings++;
        var manualBookingDateTime = bookingDate.ToDateTime(startTime);
        if (manualBookingDateTime <= DateTime.UtcNow)
            customer.LastVisit = DateTime.SpecifyKind(manualBookingDateTime, DateTimeKind.Utc);
        customer.UpdatedAt = DateTime.UtcNow;

        // Voucher redemption happens inside the same transaction as the booking — if the code
        // is invalid/expired/exhausted, the whole manual booking creation rolls back rather than
        // leaving a booking with a silently-failed "paid by voucher" note.
        if (!string.IsNullOrWhiteSpace(dto.VoucherCode))
        {
            var (voucher, discountAmount) = await _voucherService.RedeemAsync(tenantId, dto.VoucherCode, bookingPrice);
            booking.RedeemedVoucherCode = voucher.Code;
            // RedeemAsync already computes discountAmount correctly for MonetaryValue (amount
            // actually deducted) and PercentageDiscount (rounded % of the price) — it stays 0 for
            // SessionPackage since that type has no per-redemption monetary value there, but a
            // session credit covers the full service price, same as if paid in full.
            booking.VoucherDiscountAmount = voucher.Type == VoucherType.SessionPackage
                ? bookingPrice
                : discountAmount;
        }

        // Stempelpass rewards are issued on COMPLETION now (VoucherService.
        // MaybeIssueVisitRewardForCompletedBookingAsync), not at booking time.

        await _context.SaveChangesAsync();
        await tx.CommitAsync();

        _logger.LogInformation(
            "Manual booking created: {BookingNumber} for customer {CustomerId} - {FirstName} {LastName} assigned to employee {EmployeeId}",
            Booking.GenerateBookingNumber(bookingDate, booking.Id),
            customer.Id,
            customer.FirstName,
            customer.LastName,
            customer.EmployeeId
        );

        // Try to send confirmation email if email is provided.
        // SendBookingConfirmationAsync already writes its own EmailLog entry — must not be duplicated here.
        bool emailSent = false;
        if (!string.IsNullOrEmpty(customer.Email))
        {
            try
            {
                await _emailService.SendBookingConfirmationAsync(booking.Id);
                emailSent = true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not send confirmation email to {Email}", customer.Email);
            }
        }

        return new ManualBookingResponseDto(
            booking.Id,
            Booking.GenerateBookingNumber(bookingDate, booking.Id),
            booking.Status.ToString(),
            emailSent,
            new BookingDetailsDto(
                service.Id,
                service.Name,
                bookingDate.ToString("yyyy-MM-dd"),
                startTime.ToString("HH:mm"),
                endTime.ToString("HH:mm"),
                bookingPrice,
                service.Currency,
                booking.RedeemedVoucherCode,
                booking.VoucherDiscountAmount
            ),
            new CustomerBasicDto(
                customer.FirstName,
                customer.LastName,
                customer.Email,
                customer.EmployeeId
            ),
            employee != null
                ? new EmployeeDto(employee.Id, employee.Name, employee.Role, employee.Specialty)
                : null
        );
    }

    // In ManualBookingService.cs
    public async Task<EmailConflictCheckDto> CheckEmailConflictAsync(string email, string firstName, string lastName, Guid? employeeId)
    {
        var tenantId = _tenantContext.TenantId;
        if (string.IsNullOrWhiteSpace(email) || !tenantId.HasValue)
        {
            return new EmailConflictCheckDto { HasConflict = false };
        }

        var normalizedEmail = email.Trim().ToLower();
        var existingCustomer = await _context.Customers
            .FirstOrDefaultAsync(c => c.TenantId == tenantId.Value
                && c.Email != null
                && c.Email.ToLower() == normalizedEmail
                && (!employeeId.HasValue || c.EmployeeId == employeeId.Value));

        if (existingCustomer == null)
        {
            return new EmailConflictCheckDto { HasConflict = false };
        }

        // Check if names match
        string existingFullName = $"{existingCustomer.FirstName} {existingCustomer.LastName}".Trim();
        string newFullName = $"{firstName} {lastName}".Trim();

        bool namesMatch = string.Equals(existingFullName, newFullName, StringComparison.OrdinalIgnoreCase);

        if (!namesMatch)
        {
            return new EmailConflictCheckDto
            {
                HasConflict = true,
                ExistingName = existingFullName,
                ExistingEmail = existingCustomer.Email
            };
        }

        return new EmailConflictCheckDto { HasConflict = false };
    }

    public async Task<ManualBookingResponseDto?> GetManualBookingByIdAsync(Guid id)
    {
        var booking = await _context.Bookings
            .Include(b => b.Customer)
            .Include(b => b.Service)
            .Include(b => b.Employee)
            .FirstOrDefaultAsync(b => b.Id == id);

        if (booking == null) return null;

        return new ManualBookingResponseDto(
            booking.Id,
            Booking.GenerateBookingNumber(booking.BookingDate, booking.Id),
            booking.Status.ToString(),
            booking.ConfirmationSentAt.HasValue,
            new BookingDetailsDto(
                booking.Service.Id,
                booking.Service.Name,
                booking.BookingDate.ToString("yyyy-MM-dd"),
                booking.StartTime.ToString("HH:mm"),
                booking.EndTime.ToString("HH:mm"),
                booking.PriceOverride ?? booking.Service.Price,
                booking.Service.Currency,
                booking.RedeemedVoucherCode,
                booking.VoucherDiscountAmount
            ),
            new CustomerBasicDto(
                booking.Customer.FirstName,
                booking.Customer.LastName,
                booking.Customer.Email,
                booking.Customer.EmployeeId
            ),
            booking.Employee != null
                ? new EmployeeDto(booking.Employee.Id, booking.Employee.Name, booking.Employee.Role, booking.Employee.Specialty)
                : null
        );
    }

    // Public (like BookingService.FindOrCreateCustomerForPublicBookingAsync) only so it is directly
    // unit-testable — CreateManualBookingAsync opens a SERIALIZABLE transaction EF InMemory can't run.
    //
    // E-mail and phone identify a person studio-wide, so they are matched across the WHOLE tenant
    // (same as the public booking flow). Previously they were scoped to the appointment's employee:
    // an admin booking an existing client with employee B created a SECOND customer record whenever
    // that client "belonged" to employee A or to nobody — splitting her history, treatment packages,
    // stamp card and referral rewards across two Kundenkarteien. Name-only matching stays scoped to
    // the employee: two different people can share a name, so it is only a weak signal.
    public async Task<Customer> FindOrCreateCustomerForManualBookingAsync(CreateManualBookingDto dto, Guid? employeeId)
    {
        var tenantId = _tenantContext.TenantId
            ?? throw new InvalidOperationException("TenantId fehlt");

        // Normalize: treat empty/whitespace as null so unique indexes work correctly
        var email = string.IsNullOrWhiteSpace(dto.Email) ? null : dto.Email.Trim();
        var phone = string.IsNullOrWhiteSpace(dto.Phone) ? null : dto.Phone.Trim();
        var firstName = dto.FirstName.Trim();
        var lastName = dto.LastName.Trim();

        Customer? customer = null;

        // 1. Find by email (studio-wide — an e-mail address is one person)
        if (email != null)
        {
            customer = await _context.Customers
                .Where(c => c.TenantId == tenantId && c.Email != null && c.Email.ToLower() == email.ToLower())
                .OrderBy(c => c.CreatedAt)
                .FirstOrDefaultAsync();

            if (customer != null)
                _logger.LogInformation("Found existing customer by email: {Email} for employee {EmployeeId}", email, employeeId);
        }

        // 2. Find by phone (studio-wide)
        if (customer == null && phone != null)
        {
            customer = await _context.Customers
                .Where(c => c.TenantId == tenantId && c.Phone == phone)
                .OrderBy(c => c.CreatedAt)
                .FirstOrDefaultAsync();

            if (customer != null)
                _logger.LogInformation("Found existing customer by phone: {Phone} for employee {EmployeeId}", phone, employeeId);
        }

        // 3. Find by name (weak signal — stays scoped to the appointment's employee)
        if (customer == null)
        {
            customer = await _context.Customers
                .FirstOrDefaultAsync(c =>
                    c.TenantId == tenantId &&
                    c.FirstName.ToLower() == firstName.ToLower() &&
                    c.LastName.ToLower() == lastName.ToLower() &&
                    (!employeeId.HasValue || c.EmployeeId == employeeId.Value));

            if (customer != null)
                _logger.LogInformation("Found existing customer by name: {FirstName} {LastName} for employee {EmployeeId}",
                    firstName, lastName, employeeId);
        }

        if (customer != null)
        {
            // Update name
            customer.FirstName = firstName;
            customer.LastName = lastName;
            customer.UpdatedAt = DateTime.UtcNow;

            // Update email only if provided and not taken by another customer of this employee
            if (email != null && customer.Email != email)
            {
                var emailTaken = await _context.Customers
                    .AnyAsync(c => c.TenantId == tenantId
                        && c.Email == email
                        && c.Id != customer.Id);

                if (!emailTaken)
                    customer.Email = email;
            }

            // Update phone only if provided and different
            if (phone != null && customer.Phone != phone)
            {
                var phoneTaken = await _context.Customers
                    .AnyAsync(c => c.TenantId == tenantId
                        && c.Phone == phone
                        && c.Id != customer.Id);

                if (!phoneTaken)
                    customer.Phone = phone;
            }

            // Ensure employee is assigned
            if (!customer.EmployeeId.HasValue && employeeId.HasValue)
                customer.EmployeeId = employeeId;

            _logger.LogInformation("Updated existing customer: {CustomerId} for employee {EmployeeId}",
                customer.Id, customer.EmployeeId);
        }
        else
        {
            // Create new customer and assign to employee
            customer = new Customer
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                FirstName = firstName,
                LastName = lastName,
                Email = email,   // null if not provided
                Phone = phone,   // null if not provided
                EmployeeId = employeeId, // Assign to the employee creating the booking
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                TotalBookings = 0,
                NoShowCount = 0,
            };

            _context.Customers.Add(customer);
            _logger.LogInformation("Created new customer: {FirstName} {LastName} for employee {EmployeeId}",
                firstName, lastName, employeeId);
        }

        return customer;
    }

    private async Task<bool> IsSlotAvailableAsync(
        Guid tenantId,
        DateOnly date,
        TimeOnly startTime,
        TimeOnly endTime,
        Guid? employeeId = null)
    {
        // CASE 1: Specific employee requested
        if (employeeId.HasValue)
        {
            // Check for conflicting bookings for this specific employee
            var hasBookingConflict = await _context.Bookings
                .AnyAsync(b =>
                    b.TenantId == tenantId &&
                    b.BookingDate == date &&
                    (b.EmployeeId == employeeId.Value || b.SecondEmployeeId == employeeId.Value) &&
                    b.Status != BookingStatus.Cancelled &&
                    b.StartTime < endTime &&
                    b.EndTime > startTime);

            if (hasBookingConflict)
                return false;

            // Check for blocked slots for this specific employee
            var hasBlockedConflict = await _context.BlockedTimeSlots
                .AnyAsync(bs =>
                    bs.TenantId == tenantId &&
                    bs.BlockDate == date &&
                    bs.EmployeeId == employeeId.Value &&
                    bs.StartTime < endTime &&
                    bs.EndTime > startTime);

            return !hasBlockedConflict;
        }

        // CASE 2: No employee specified - check if ANY active employee is available
        else
        {
            var activeEmployees = await _context.Employees
                .Where(e => e.TenantId == tenantId && e.IsActive)
                .Select(e => e.Id)
                .ToListAsync();

            foreach (var empId in activeEmployees)
            {
                // Check bookings for this employee
                var hasBookingConflict = await _context.Bookings
                    .AnyAsync(b =>
                        b.TenantId == tenantId &&
                        b.BookingDate == date &&
                        b.EmployeeId == empId &&
                        b.Status != BookingStatus.Cancelled &&
                        b.StartTime < endTime &&
                        b.EndTime > startTime);

                if (hasBookingConflict)
                    continue;

                // Check blocked slots for this employee
                var hasBlockedConflict = await _context.BlockedTimeSlots
                    .AnyAsync(bs =>
                        bs.TenantId == tenantId &&
                        bs.BlockDate == date &&
                        bs.EmployeeId == empId &&
                        bs.StartTime < endTime &&
                        bs.EndTime > startTime);

                if (!hasBlockedConflict)
                    return true; // Found at least one available employee
            }

            return false; // No employee available
        }
    }
}
