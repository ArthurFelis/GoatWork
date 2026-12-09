import { carregarNavbar } from '../components/navbar.js';
import { carregarFooter } from '../components/footer.js';
import { toast, erro as toastErro, comCarregamento } from '../components/toast.js';
import { ofertasDoPedido } from '../api/pedidos.js';
import { recusarContrato } from '../api/contratos.js';
import { enviarMensagem } from '../api/chats.js';
import { exigirUsuario, param } from '../utils/storage.js';
import { data, esc, moeda, nota } from '../utils/formatadores.js';

exigirUsuario(['CLIENTE']);
carregarNavbar('contratos');
carregarFooter();

const $ = (s) => document.querySelector(s);
const idPedido = Number(param('pedido'));

const SITUACAO = {
    ORCAMENTO_RECEBIDO: ['Orçamento recebido', 'badge--peach'],
    EM_NEGOCIACAO: ['Em negociação', 'badge--blue'],
    CONTRATADA: ['Contratado', 'badge--green'],
    ENCERRADA: ['Encerrada', 'badge--sand']
};

function card(o, menorValor) {
    const [rotulo, classe] = SITUACAO[o.situacao] ?? [o.situacao, 'badge--sand'];
    const melhor = o.situacao === 'ORCAMENTO_RECEBIDO' && menorValor !== null && o.valor === menorValor;
    const temValor = o.valor !== null && o.valor !== undefined;

    let acoes;
    if (o.situacao === 'ORCAMENTO_RECEBIDO') {
        acoes = `
            <a class="btn btn-primary btn-block" href="contrato.html?id=${o.idContrato}">Ver contrato e assinar</a>
            <div class="of-acoes-linha">
                <button class="btn btn-outline" type="button" data-recusar="${o.idContrato}">Recusar</button>
                <a class="btn btn-secondary" href="chat.html?chat=${o.idChat}">Abrir chat</a>
            </div>`;
    } else if (o.situacao === 'EM_NEGOCIACAO') {
        acoes = `
            <a class="btn btn-primary btn-block" href="chat.html?chat=${o.idChat}">Abrir chat</a>
            <button class="btn btn-secondary btn-block" type="button" data-pedir="${o.idChat}">Pedir orçamento</button>`;
    } else if (o.situacao === 'CONTRATADA') {
        acoes = `<a class="btn btn-primary btn-block" href="contrato.html?id=${o.idContrato}">Ver contrato</a>`;
    } else {
        acoes = `<a class="btn btn-secondary btn-block" href="chat.html?chat=${o.idChat}">Ver conversa</a>`;
    }

    return `
        <article class="of-card ${melhor ? 'is-melhor' : ''} ${o.situacao === 'ENCERRADA' ? 'is-encerrada' : ''}">
            <div class="of-topo">
                <span class="avatar">${esc(o.iniciais)}</span>
                <div>
                    <strong>${esc(o.trabalhador)}</strong>
                    <span>${esc(o.profissao ?? 'Profissional')} · ★ ${nota(o.nota)} · ${o.servicos} serviços</span>
                </div>
            </div>
            <div class="of-selos">
                <span class="badge ${classe}">${rotulo}</span>
                ${melhor ? '<span class="badge badge--green">Menor valor</span>' : ''}
                ${o.verificado ? '<span class="badge badge--outline">Perfil verificado</span>' : ''}
            </div>
            ${temValor ? `<div class="of-valor">${moeda(o.valor)}</div>` : '<div class="of-sem-valor">Ainda sem orçamento</div>'}
            <dl class="of-dados">
                <div><dt>Data</dt><dd>${o.data ? data(o.data) : 'A combinar'}</dd></div>
                <div><dt>Horário</dt><dd>${esc(o.hora ?? 'A combinar')}</dd></div>
                <div><dt>Local</dt><dd>${esc(o.local ?? 'A combinar')}</dd></div>
            </dl>
            <div class="of-acoes">${acoes}</div>
        </article>`;
}

function render(d) {
    const p = d.pedido;
    document.title = `Ofertas do pedido ${p.numero} — GoatWork`;
    $('#numero').textContent = `Pedido ${p.numero} · ${p.categoria}`;
    $('#subtitulo').textContent = `${p.titulo}. Compare os orçamentos e escolha o profissional.`;

    const orcamentos = d.ofertas.filter((o) => o.situacao === 'ORCAMENTO_RECEBIDO' && o.valor !== null);
    const menor = orcamentos.length >= 2 ? Math.min(...orcamentos.map((o) => o.valor)) : null;
    const negociando = d.ofertas.filter((o) => o.situacao !== 'ENCERRADA').length;

    const resumo = $('#resumo');
    resumo.innerHTML = `
        <dl class="info-strip">
            <div><dt>Profissionais</dt><dd>${negociando} em negociação</dd></div>
            <div><dt>Orçamentos recebidos</dt><dd>${orcamentos.length}</dd></div>
            <div><dt>Menor valor</dt><dd>${orcamentos.length ? moeda(Math.min(...orcamentos.map((o) => o.valor))) : '—'}</dd></div>
            <div><dt>Maior valor</dt><dd>${orcamentos.length ? moeda(Math.max(...orcamentos.map((o) => o.valor))) : '—'}</dd></div>
        </dl>`;
    resumo.hidden = d.ofertas.length === 0;

    $('#ofertas').innerHTML = d.ofertas.length
        ? d.ofertas.map((o) => card(o, menor)).join('')
        : `<div class="empty"><strong>Nenhum profissional aceitou ainda</strong>${p.status === 'PUBLICADO'
            ? 'Assim que um profissional aceitar o convite, a negociação aparece aqui.'
            : 'Este pedido ainda não foi enviado aos profissionais.'}</div>`;
}

$('#ofertas').addEventListener('click', (e) => {
    const recusar = e.target.closest('[data-recusar]');
    const pedir = e.target.closest('[data-pedir]');
    if (recusar) {
        comCarregamento(recusar, async () => {
            try {
                await recusarContrato(Number(recusar.dataset.recusar));
                toast('Orçamento recusado. O profissional pode enviar um novo.');
                await carregar();
            } catch (err) {
                toastErro(err);
            }
        });
    } else if (pedir) {
        comCarregamento(pedir, async () => {
            try {
                await enviarMensagem(Number(pedir.dataset.pedir), 'Olá! Pode me enviar o orçamento pela GoatWork com valor, data e horário?');
                toast('Pedido de orçamento enviado no chat.');
            } catch (err) {
                toastErro(err);
            }
        });
    }
});

async function carregar() {
    try {
        render(await ofertasDoPedido(idPedido));
    } catch (e) {
        $('#ofertas').innerHTML = `<div class="empty">${esc(e.message)}</div>`;
    }
}

carregar();
