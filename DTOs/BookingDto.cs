// GentleBook.Api/DTOs/BookingDtos.cs
namespace GentleBook.Api.DTOs;

public record CreateBookingDto(
    Guid ServiceId,
    string BookingDate,      // YYYY-MM-DD
    string StartTime,        // HH:mm
    CustomerInfoDto Customer,
    string? CustomerNotes,
    Guid? EmployeeId,       // optional – chosen employee
    string? WaitlistToken = null,
    // Personal package booking link (TreatmentPackage.BookingToken). The server resolves the
    // package + customer from it; never trusts a client-sent package/customer id.
    string? PackageToken = null,
    // "Freunde machen Freude": the referrer's public code from ?ref=… (optional, never trusted
    // beyond looking up a customer of the SAME studio; invalid codes are silently ignored).
    string? ReferralCode = null,
    // Unticked by default on the form. True only starts the double opt-in (confirmation email);
    // false never revokes an existing consent.
    bool MarketingConsent = false,
    // Friseur: chosen hair length ("Short" | "Medium" | "Long") for services with length pricing.
    string? HairLength = null,
    // Beauty: answers to the service's health questions (key → true = "Ja"). Only checked, never stored.
    Dictionary<string, bool>? HealthAnswers = null,
    // Customer confirms the service's minimum age (Service.MinimumAge), e.g. 18 for tattoos.
    bool AgeConfirmed = false
    // No LocationId here on purpose: Booking.LocationId is derived from the booked Service's
    // LocationId (BookingService.CreateBookingAsync) — the location is already implied by
    // which service was picked, and trusting a client-supplied location would let it diverge
    // from the service's actual location.
);

public record CustomerInfoDto(
    string FirstName,
    string LastName,
    string? Email,
    string? Phone
);

public record BookingResponseDto(
    Guid Id,
    string BookingNumber,
    string Status,
    bool ConfirmationSent,
    BookingDetailsDto Booking,
    CustomerToBookingDto Customer,
    EmployeeDto? Employee
);

public record BookingDetailsDto(
    Guid ServiceId,
    string ServiceName,
    string BookingDate,
    string StartTime,
    string EndTime,
    decimal Price,
    string Currency,
    string? RedeemedVoucherCode = null,
    decimal? VoucherDiscountAmount = null
);

public record CustomerToBookingDto(
    string FirstName,
    string LastName,
    string? Email
);

public record EmployeeDto(
    Guid Id,
    string Name,
    string Role,
    string? Specialty
);

public record CancelBookingDto(
    string? Reason,
    bool NotifyCustomer = true
);

public record CancelBookingResponseDto(
    bool Success,
    string Message,
    bool RefundIssued = false
);
