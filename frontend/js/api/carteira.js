import { baixar, get, post } from './client.js';

export const obterCarteira = () => get('/carteira');
export const sacar = (valor, tipoChave, chave) => post('/carteira/saques', { valor, tipoChave, chave });
export const comprovanteSaque = (idSaque) => baixar(`/carteira/saques/${idSaque}/comprovante`);
