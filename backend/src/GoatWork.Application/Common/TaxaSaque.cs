namespace GoatWork.Application.Common;

/// <summary>
/// Taxa cobrada quando o trabalhador retira dinheiro da carteira, por faixa do valor retirado:
/// até R$ 3.000 = 8% · até R$ 5.000 = 7% · até R$ 10.000 = 6% · até R$ 20.000 = 5% ·
/// até R$ 50.000 = 4% · acima de R$ 50.000 = 3%.
/// </summary>
public static class TaxaSaque
{
    /// <summary>Limite superior de cada faixa (null = sem limite) e o percentual cobrado.</summary>
    public static readonly IReadOnlyList<(decimal? Ate, decimal Percentual)> Faixas = new (decimal?, decimal)[]
    {
        (3_000m, 8m),
        (5_000m, 7m),
        (10_000m, 6m),
        (20_000m, 5m),
        (50_000m, 4m),
        (null, 3m)
    };

    public static decimal Percentual(decimal valor) =>
        Faixas.First(f => f.Ate is null || valor <= f.Ate.Value).Percentual;

    /// <summary>Calcula a taxa e o valor que chega na conta do trabalhador.</summary>
    public static (decimal Percentual, decimal Taxa, decimal Liquido) Calcular(decimal valor)
    {
        var percentual = Percentual(valor);
        var taxa = Math.Round(valor * percentual / 100m, 2, MidpointRounding.AwayFromZero);
        return (percentual, taxa, valor - taxa);
    }
}
