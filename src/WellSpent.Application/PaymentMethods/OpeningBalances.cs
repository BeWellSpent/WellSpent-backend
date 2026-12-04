namespace WellSpent.Application.PaymentMethods;

public static class OpeningBalances
{
    /// <summary>The instant a manual opening balance is true from: the start of the given day, or today when none was given.</summary>
    public static DateTimeOffset AsOf(DateOnly? date) =>
        new((date ?? DateOnly.FromDateTime(DateTime.UtcNow)).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
}
