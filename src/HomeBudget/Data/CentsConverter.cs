using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace HomeBudget.Data;

public class CentsConverter() : ValueConverter<decimal, long>(
    dollars => (long)decimal.Round(dollars * 100m, 0, MidpointRounding.AwayFromZero),
    cents => cents / 100m);
