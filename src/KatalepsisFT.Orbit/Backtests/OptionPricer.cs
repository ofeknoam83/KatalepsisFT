// Copied from Katalepsis Horizen.Ria/Backtests/OptionPricer.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;

namespace KatalepsisFT.Orbit.Backtests;

/// <summary>
/// Black-Scholes (rate 0, no carry) for backtests. σ = the underlying's implied-volatility index, plus a simple put skew of
/// +2 volatility points per 10% out of the money. Prices are USD per unit of underlying (linear options).
/// </summary>
public static class OptionPricer
{
    /// <summary>Volatility points added per unit of put out-of-the-moneyness (0.20 = +2 points per 10% OTM).</summary>
    public const double PutSkewPerMoneyness = 0.20;

    public static double SkewedVolatility(OptionRight right, double atmVolatility, double spot, double strike)
    {
        if (right == OptionRight.Put && spot > 0 && strike < spot)
        {
            return atmVolatility + PutSkewPerMoneyness * (1.0 - strike / spot);
        }

        return atmVolatility;
    }

    public static double Intrinsic(OptionRight right, double spot, double strike) =>
        right == OptionRight.Call ? Math.Max(0.0, spot - strike) : Math.Max(0.0, strike - spot);

    /// <summary>Black-Scholes price with the skewed σ; intrinsic value at or after expiry.</summary>
    public static double Price(OptionRight right, double spot, double strike, double years, double atmVolatility)
    {
        double sigma = SkewedVolatility(right, atmVolatility, spot, strike);
        if (years <= 0 || sigma <= 0 || spot <= 0 || strike <= 0)
        {
            return Intrinsic(right, spot, strike);
        }

        (double d1, double d2) = D(spot, strike, years, sigma);
        return right == OptionRight.Call
            ? spot * NormalCdf(d1) - strike * NormalCdf(d2)
            : strike * NormalCdf(-d2) - spot * NormalCdf(-d1);
    }

    /// <summary>Price, delta and the skewed σ in one evaluation (synthetic chains).</summary>
    public static (double Price, double Delta, double Volatility) Quote(OptionRight right, double spot, double strike, double years, double atmVolatility)
    {
        double sigma = SkewedVolatility(right, atmVolatility, spot, strike);
        if (years <= 0 || sigma <= 0 || spot <= 0 || strike <= 0)
        {
            return (Intrinsic(right, spot, strike), Delta(right, spot, strike, years, atmVolatility), sigma);
        }

        (double d1, double d2) = D(spot, strike, years, sigma);
        if (right == OptionRight.Call)
        {
            double nd1 = NormalCdf(d1);
            return (spot * nd1 - strike * NormalCdf(d2), nd1, sigma);
        }

        double nMinusD1 = NormalCdf(-d1);
        return (strike * NormalCdf(-d2) - spot * nMinusD1, -nMinusD1, sigma);
    }

    public static double Delta(OptionRight right, double spot, double strike, double years, double atmVolatility)
    {
        double sigma = SkewedVolatility(right, atmVolatility, spot, strike);
        if (years <= 0 || sigma <= 0 || spot <= 0 || strike <= 0)
        {
            bool itm = Intrinsic(right, spot, strike) > 0;
            return right == OptionRight.Call ? (itm ? 1.0 : 0.0) : (itm ? -1.0 : 0.0);
        }

        double d1 = D(spot, strike, years, sigma).D1;
        return right == OptionRight.Call ? NormalCdf(d1) : NormalCdf(d1) - 1.0;
    }

    /// <summary>Standard normal CDF (Hart / West double-precision approximation).</summary>
    public static double NormalCdf(double x)
    {
        double xAbs = Math.Abs(x);
        double c;
        if (xAbs > 37)
        {
            c = 0;
        }
        else
        {
            double e = Math.Exp(-xAbs * xAbs / 2);
            if (xAbs < 7.07106781186547)
            {
                double b = 3.52624965998911E-02 * xAbs + 0.700383064443688;
                b = b * xAbs + 6.37396220353165;
                b = b * xAbs + 33.912866078383;
                b = b * xAbs + 112.079291497871;
                b = b * xAbs + 221.213596169931;
                b = b * xAbs + 220.206867912376;
                c = e * b;
                b = 8.83883476483184E-02 * xAbs + 1.75566716318264;
                b = b * xAbs + 16.064177579207;
                b = b * xAbs + 86.7807322029461;
                b = b * xAbs + 296.564248779674;
                b = b * xAbs + 637.333633378831;
                b = b * xAbs + 793.826512519948;
                b = b * xAbs + 440.413735824752;
                c /= b;
            }
            else
            {
                double b = xAbs + 0.65;
                b = xAbs + 4 / b;
                b = xAbs + 3 / b;
                b = xAbs + 2 / b;
                b = xAbs + 1 / b;
                c = e / b / 2.506628274631;
            }
        }

        return x > 0 ? 1 - c : c;
    }

    private static (double D1, double D2) D(double spot, double strike, double years, double sigma)
    {
        double sqrtT = Math.Sqrt(years);
        double d1 = (Math.Log(spot / strike) + 0.5 * sigma * sigma * years) / (sigma * sqrtT);
        return (d1, d1 - sigma * sqrtT);
    }
}
