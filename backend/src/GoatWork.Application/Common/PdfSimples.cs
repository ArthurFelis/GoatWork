using System.Globalization;
using System.Text;

namespace GoatWork.Application.Common;

/// <summary>
/// Gerador de PDF de uma página (A4) com texto, retângulos e linhas, sem dependências externas.
/// Usado no comprovante de saque. Fontes: Helvetica e Helvetica-Bold (padrão de todo leitor de PDF),
/// com codificação WinAnsi para os acentos do português.
/// </summary>
public class PdfSimples
{
    public readonly record struct Cor(double R, double G, double B);

    public static readonly Cor Azul = new(12 / 255.0, 30 / 255.0, 68 / 255.0);
    public static readonly Cor Laranja = new(254 / 255.0, 137 / 255.0, 60 / 255.0);
    public static readonly Cor Marrom = new(153 / 255.0, 60 / 255.0, 11 / 255.0);
    public static readonly Cor Branco = new(1, 1, 1);
    public static readonly Cor CinzaClaro = new(0.82, 0.85, 0.92);
    public static readonly Cor Cinza = new(0.42, 0.38, 0.36);
    public static readonly Cor Escuro = new(0.18, 0.15, 0.13);
    public static readonly Cor Borda = new(0.91, 0.88, 0.84);

    private readonly StringBuilder _conteudo = new();

    private static string N(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
    private static string C(Cor c) => $"{N(c.R)} {N(c.G)} {N(c.B)}";

    public void Retangulo(double x, double y, double largura, double altura, Cor cor) =>
        _conteudo.Append($"q {C(cor)} rg {N(x)} {N(y)} {N(largura)} {N(altura)} re f Q\n");

    public void Linha(double x1, double y1, double x2, double y2, Cor cor, double espessura = 0.8) =>
        _conteudo.Append($"q {C(cor)} RG {N(espessura)} w {N(x1)} {N(y1)} m {N(x2)} {N(y2)} l S Q\n");

    public void Texto(double x, double y, double tamanho, string texto, bool negrito = false, Cor? cor = null)
    {
        var c = cor ?? Escuro;
        _conteudo.Append($"BT {C(c)} rg /{(negrito ? "F2" : "F1")} {N(tamanho)} Tf {N(x)} {N(y)} Td ({Escapar(texto)}) Tj ET\n");
    }

    /// <summary>Converte para WinAnsi (Latin-1 + alguns símbolos) e escapa os caracteres especiais do PDF.</summary>
    private static string Escapar(string texto)
    {
        var sb = new StringBuilder();
        foreach (var ch in texto)
        {
            int codigo = ch switch
            {
                '—' => 0x97,
                '–' => 0x96,
                '•' => 0x95,
                '…' => 0x85,
                '“' => 0x93,
                '”' => 0x94,
                '‘' => 0x91,
                '’' => 0x92,
                '€' => 0x80,
                ' ' or ' ' => 0x20,
                _ when ch <= 0xFF => ch,
                _ => '?'
            };
            if (codigo is '(' or ')' or '\\') sb.Append('\\').Append((char)codigo);
            else if (codigo < 0x20 || codigo > 0x7E) sb.Append('\\').Append(Convert.ToString(codigo, 8).PadLeft(3, '0'));
            else sb.Append((char)codigo);
        }
        return sb.ToString();
    }

    public byte[] Gerar()
    {
        var conteudo = _conteudo.ToString();
        var objetos = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 4 0 R /F2 5 0 R >> >> /Contents 6 0 R >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>",
            $"<< /Length {Encoding.ASCII.GetByteCount(conteudo)} >>\nstream\n{conteudo}endstream",
            $"<< /Title (Comprovante de saque) /Producer (GoatWork) /CreationDate (D:{DateTime.Now:yyyyMMddHHmmss}) >>"
        };

        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var i = 0; i < objetos.Count; i++)
        {
            offsets.Add(Encoding.ASCII.GetByteCount(pdf.ToString()));
            pdf.Append($"{i + 1} 0 obj\n{objetos[i]}\nendobj\n");
        }

        var xref = Encoding.ASCII.GetByteCount(pdf.ToString());
        pdf.Append($"xref\n0 {objetos.Count + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets) pdf.Append($"{o:D10} 00000 n \n");
        pdf.Append($"trailer\n<< /Size {objetos.Count + 1} /Root 1 0 R /Info {objetos.Count} 0 R >>\nstartxref\n{xref}\n%%EOF\n");

        // Todo o conteúdo já é ASCII (acentos viraram sequências octais \351 etc.)
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }
}
