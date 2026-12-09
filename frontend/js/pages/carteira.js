import { carregarNavbar } from '../components/navbar.js';
import { carregarFooter } from '../components/footer.js';
import { toast, erro as toastErro, comCarregamento } from '../components/toast.js';
import { comprovanteSaque, obterCarteira, sacar } from '../api/carteira.js';
import { exigirUsuario } from '../utils/storage.js';
import { dataHora, esc, lerMoeda, moeda } from '../utils/formatadores.js';
import {
    cnpjValido, cpfValido, emailValido, mascaraCnpj, mascaraCpf, mascaraTelefone, soDigitos
} from '../utils/validacoes.js';

exigirUsuario(['TRABALHADOR']);
carregarNavbar('carteira');
carregarFooter();

const $ = (s) => document.querySelector(s);
const erro = $('#erro');
const campoValor = $('#valor');
const campoChave = $('#chave');
const tipoChave = $('#tipo-chave');
const botao = $('#btn-retirar');
let carteira = null;
let filtro = '';
let confirmando = false;

const SITUACAO = {
    LIBERADO: ['Liberado', 'badge--green'],
    EM_CUSTODIA: ['Em custódia', 'badge--peach'],
    PAGO: ['Transferido', 'badge--blue'],
    SOLICITADO: ['Processando', 'badge--sand'],
    FALHOU: ['Falhou · estornado', 'badge--red']
};

const CHAVES = {
    CPF: { placeholder: '000.000.000-00', mascara: mascaraCpf, modo: 'numeric', valida: cpfValido, erro: 'Informe um CPF válido.' },
    CNPJ: { placeholder: '00.000.000/0000-00', mascara: mascaraCnpj, modo: 'numeric', valida: cnpjValido, erro: 'Informe um CNPJ válido.' },
    EMAIL: { placeholder: 'voce@email.com', mascara: null, modo: 'email', valida: emailValido, erro: 'Informe um e-mail válido.' },
    TELEFONE: { placeholder: '(11) 90000-0000', mascara: mascaraTelefone, modo: 'tel', valida: (v) => [10, 11].includes(soDigitos(v).length), erro: 'Informe o celular com DDD.' },
    ALEATORIA: {
        placeholder: '123e4567-e89b-12d3-a456-426614174000', mascara: null, modo: 'text',
        valida: (v) => /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(v.trim()),
        erro: 'A chave aleatória tem 36 caracteres (letras, números e hífens).'
    }
};

// Valor digitado em reais: "350" = R$ 350,00 e "350,5" = R$ 350,50 (vírgula para centavos)
function mascaraReais(v) {
    let texto = String(v).replace(/[^\d,]/g, '');
    const virgula = texto.indexOf(',');
    let inteiro = virgula >= 0 ? texto.slice(0, virgula) : texto;
    let centavos = virgula >= 0 ? texto.slice(virgula + 1).replace(/,/g, '').slice(0, 2) : null;
    inteiro = inteiro.replace(/^0+(?=\d)/, '').slice(0, 9);
    if (!inteiro && centavos === null) return '';
    const milhar = (inteiro || '0').replace(/\B(?=(\d{3})+(?!\d))/g, '.');
    return `R$ ${milhar}${centavos !== null ? `,${centavos}` : ''}`;
}

const reais = (n) => moeda(n).replace(/\u00a0/g, ' ');

/** Mesmo cálculo do servidor (TaxaSaque.cs): percentual pela faixa, arredondado em centavos. */
function calcularTaxa(valor) {
    const faixas = carteira?.faixasTaxa ?? [];
    const faixa = faixas.find((f) => f.ate === null || valor <= f.ate) ?? faixas[faixas.length - 1];
    const percentual = faixa ? faixa.percentual : 0;
    const taxa = Math.round(valor * percentual + 1e-9) / 100;
    return { percentual, taxa, liquido: Math.round((valor - taxa) * 100) / 100 };
}

const pct = (n) => `${Number(n).toLocaleString('pt-BR', { maximumFractionDigits: 2 })}%`;

campoValor.addEventListener('input', () => {
    campoValor.value = mascaraReais(campoValor.value);
});
campoChave.addEventListener('input', () => {
    const m = CHAVES[tipoChave.value].mascara;
    if (m) campoChave.value = m(campoChave.value);
});

function mostrarErro(msg) {
    erro.textContent = msg;
    erro.hidden = !msg;
}

function cancelarConfirmacao() {
    confirmando = false;
    $('#confirmar').hidden = true;
    botao.hidden = false;
}

function atualizarChave(limpar = true) {
    const cfg = CHAVES[tipoChave.value];
    campoChave.placeholder = cfg.placeholder;
    campoChave.inputMode = cfg.modo;
    if (limpar) campoChave.value = '';
    $('#btn-meu-doc').hidden = !carteira || tipoChave.value !== carteira.documentoTipo;
    cancelarConfirmacao();
}

function atualizarCalculo() {
    const valor = lerMoeda(campoValor.value) ?? 0;
    const { percentual, taxa, liquido } = calcularTaxa(valor);
    $('#calc-valor').textContent = reais(valor);
    $('#calc-taxa-rotulo').textContent = valor > 0 ? `Taxa de saque (${pct(percentual)})` : 'Taxa de saque';
    $('#calc-taxa').textContent = `− ${reais(taxa)}`;
    $('#calc-liquido').textContent = reais(Math.max(liquido, 0));
}

function atualizarBotao() {
    atualizarCalculo();
    if (!carteira) {
        botao.disabled = true;
        botao.textContent = 'Carregando…';
        return;
    }
    const valor = lerMoeda(campoValor.value) ?? 0;
    if (carteira.disponivel <= 0) {
        botao.disabled = true;
        botao.textContent = 'Sem saldo para retirar';
    } else if (carteira.disponivel < carteira.saqueMinimo) {
        botao.disabled = true;
        botao.textContent = `Saldo abaixo do mínimo de ${reais(carteira.saqueMinimo)}`;
    } else {
        botao.disabled = false;
        botao.textContent = valor > 0 ? `Retirar ${reais(valor)}` : 'Retirar';
    }
}

function renderFaixas(faixas) {
    let anterior = 0;
    $('#faixas').innerHTML = faixas.map((f) => {
        const rotulo = f.ate === null
            ? `Acima de ${reais(anterior)}`
            : anterior === 0 ? `Até ${reais(f.ate)}` : `${reais(anterior + 0.01)} a ${reais(f.ate)}`;
        if (f.ate !== null) anterior = f.ate;
        return `<tr><td>${rotulo}</td><td>${pct(f.percentual)}</td></tr>`;
    }).join('');
}

async function abrirComprovante(idSaque, botaoOrigem) {
    // A janela é aberta no clique (antes do download) para o navegador não bloquear o pop-up
    const janela = window.open('', '_blank');
    await comCarregamento(botaoOrigem, async () => {
        try {
            const pdf = await comprovanteSaque(idSaque);
            const url = URL.createObjectURL(new Blob([pdf], { type: 'application/pdf' }));
            if (janela) {
                janela.location.href = url;
            } else {
                const a = document.createElement('a');
                a.href = url;
                a.download = `comprovante-saque-${String(idSaque).padStart(6, '0')}.pdf`;
                a.click();
            }
            setTimeout(() => URL.revokeObjectURL(url), 60000);
        } catch (err) {
            janela?.close();
            toastErro(err);
        }
    });
}

function renderMovimentos() {
    const lista = carteira.movimentacoes.filter((m) => !filtro
        || (filtro === 'ENTRADA' ? m.tipo !== 'SAQUE' : m.tipo === 'SAQUE'));
    document.querySelectorAll('#filtros .chip').forEach((c) => c.setAttribute('aria-pressed', String(c.dataset.filtro === filtro)));

    $('#movimentos').innerHTML = lista.length ? lista.map((m) => {
        const [rotulo, classe] = SITUACAO[m.situacao] ?? [m.situacao, 'badge--sand'];
        const classeValor = m.situacao === 'FALHOU' ? 'is-falhou' : m.tipo === 'SAQUE' ? 'is-saque' : m.tipo === 'A_RECEBER' ? 'is-pendente' : 'is-entrada';
        const sinal = m.tipo === 'SAQUE' ? '− ' : '+ ';
        return `
            <tr>
                <td class="cart-data">${esc(dataHora(m.data))}</td>
                <td>${esc(m.descricao)}</td>
                <td><span class="badge ${classe}">${rotulo}</span></td>
                <td class="cart-valor ${classeValor}">${sinal}${moeda(Math.abs(m.valor))}${m.tipo === 'SAQUE' && m.valorTaxa
                    ? `<small class="cart-valor-det">Taxa ${moeda(m.valorTaxa)} · recebido ${moeda(m.valorLiquido)}</small>` : ''}</td>
                <td class="cart-comp">${m.tipo === 'SAQUE' && m.situacao === 'PAGO' && m.idSaque
                    ? `<button class="cart-pdf" type="button" data-comprovante="${m.idSaque}" title="Abrir comprovante em PDF">PDF</button>`
                    : '<span class="cart-sem-comp">—</span>'}</td>
            </tr>`;
    }).join('') : `<tr><td colspan="5"><div class="empty" style="border:0"><strong>Nada por aqui ainda</strong>${filtro === 'SAQUE'
        ? 'Seus saques aparecem aqui.'
        : 'Quando um cliente aprovar uma entrega, o valor líquido entra na sua carteira.'}</div></td></tr>`;
}

function render(c) {
    carteira = c;
    $('#saldo').textContent = moeda(c.disponivel);
    $('#custodia').textContent = moeda(c.emCustodia);
    $('#recebido').textContent = moeda(c.totalRecebido);
    $('#sacado').textContent = moeda(c.totalSacado);
    $('#minimo').textContent = `Disponível: ${moeda(c.disponivel)} · mínimo por saque: ${moeda(c.saqueMinimo)}`;
    if (!campoChave.value && tipoChave.value === 'CPF' && c.documentoTipo === 'CNPJ') {
        tipoChave.value = 'CNPJ';
    }
    atualizarChave(false);
    renderFaixas(c.faixasTaxa ?? []);
    atualizarBotao();
    renderMovimentos();
}

$('#movimentos').addEventListener('click', (e) => {
    const b = e.target.closest('[data-comprovante]');
    if (b) abrirComprovante(Number(b.dataset.comprovante), b);
});

$('#filtros').addEventListener('click', (e) => {
    const chip = e.target.closest('.chip');
    if (!chip || !carteira) return;
    filtro = chip.dataset.filtro;
    renderMovimentos();
});

tipoChave.addEventListener('change', () => atualizarChave());
campoValor.addEventListener('input', () => { cancelarConfirmacao(); atualizarBotao(); });
campoChave.addEventListener('input', cancelarConfirmacao);

$('#btn-tudo').addEventListener('click', () => {
    if (!carteira) return;
    campoValor.value = moeda(carteira.disponivel);
    cancelarConfirmacao();
    atualizarBotao();
});

$('#btn-meu-doc').addEventListener('click', () => {
    if (!carteira) return;
    campoChave.value = CHAVES[carteira.documentoTipo].mascara(carteira.documento);
    cancelarConfirmacao();
});

// 1º clique valida e pede confirmação; a retirada só acontece em "Confirmar retirada"
$('#form-saque').addEventListener('submit', (e) => {
    e.preventDefault();
    mostrarErro('');
    if (!carteira || confirmando) return;
    const valor = lerMoeda(campoValor.value);
    const cfg = CHAVES[tipoChave.value];
    const chave = campoChave.value.trim();

    if (!valor || valor <= 0) return mostrarErro('Informe o valor que deseja retirar.');
    if (valor < carteira.saqueMinimo) return mostrarErro(`O valor mínimo para saque é ${moeda(carteira.saqueMinimo)}.`);
    if (valor > carteira.disponivel) return mostrarErro(`Saldo insuficiente. Disponível: ${moeda(carteira.disponivel)}.`);
    if (!chave || !cfg.valida(chave)) return mostrarErro(`Chave Pix inválida. ${cfg.erro}`);

    const { percentual, taxa, liquido } = calcularTaxa(valor);
    confirmando = true;
    botao.hidden = true;
    const caixa = $('#confirmar');
    caixa.innerHTML = `
        Confirmar a retirada de <strong>${moeda(valor)}</strong> para a chave
        <strong>${esc(tipoChave.options[tipoChave.selectedIndex].text)} ${esc(chave)}</strong>?
        <dl class="cart-calculo cart-calculo--confirmar">
            <div><dt>Taxa de saque (${pct(percentual)})</dt><dd>− ${moeda(taxa)}</dd></div>
            <div class="cart-calculo-total"><dt>Você recebe no Pix</dt><dd>${moeda(liquido)}</dd></div>
        </dl>
        <div class="cart-confirmar-acoes">
            <button class="btn btn-orange" type="button" id="btn-confirmar">Confirmar retirada</button>
            <button class="btn btn-secondary" type="button" id="btn-voltar">Voltar</button>
        </div>`;
    caixa.hidden = false;
    $('#btn-voltar').addEventListener('click', cancelarConfirmacao);
    $('#btn-confirmar').addEventListener('click', (ev) => comCarregamento(ev.currentTarget, async () => {
        try {
            const atualizada = await sacar(valor, tipoChave.value, chave);
            campoValor.value = '';
            cancelarConfirmacao();
            render(atualizada);
            const novo = atualizada.movimentacoes
                .filter((m) => m.tipo === 'SAQUE' && m.idSaque)
                .sort((a, b) => b.idSaque - a.idSaque)[0];
            if (novo?.situacao === 'PAGO') {
                caixa.innerHTML = `
                    <strong>Saque concluído.</strong> ${moeda(novo.valorLiquido ?? liquido)} enviados para a sua chave Pix.
                    <div class="cart-confirmar-acoes cart-confirmar-acoes--fim">
                        <button class="btn btn-primary" type="button" id="btn-ver-comprovante">Ver comprovante (PDF)</button>
                        <button class="btn btn-secondary" type="button" id="btn-fechar-recibo">Fechar</button>
                    </div>`;
                caixa.hidden = false;
                $('#btn-fechar-recibo').addEventListener('click', () => { caixa.hidden = true; });
                $('#btn-ver-comprovante').addEventListener('click', (b) => abrirComprovante(novo.idSaque, b.currentTarget));
            }
            toast(`Saque de ${moeda(valor)} feito. Você recebe ${moeda(liquido)} no Pix.`);
        } catch (err) {
            cancelarConfirmacao();
            mostrarErro(err.message);
            try { render(await obterCarteira()); } catch { /* mantém a tela */ }
        }
    }));
});

async function carregar() {
    try {
        render(await obterCarteira());
    } catch (e) {
        $('#movimentos').innerHTML = `<tr><td colspan="5"><div class="empty">${esc(e.message)}</div></td></tr>`;
        mostrarErro(e.message);
    }
}

carregar();
