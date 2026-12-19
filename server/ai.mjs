// server/ai.mjs
// AI 主题生成：OpenAI 兼容的 /chat/completions。页面通过 aiGenerate 拿结果，
// 主进程负责保存 baseUrl / key / model，和安卓的 AiClient 一致。

const SYSTEM = [
    '你是 Folia 的歌词视觉主题生成器。',
    '只输出一个 JSON 对象，不要 Markdown 代码块，不要解释。',
    '字段：name（中文主题名）、accent（#RRGGBB）、background（#RRGGBB）、wordColors（#RRGGBB 数组，2-4 个）。',
].join('');

export class AiClient {
    constructor({ store, log = console }) {
        this.store = store;
        this.log = log;
        this.pending = new Map();
    }

    settings() {
        const ai = this.store.data.ai || {};
        return {
            baseUrl: ai.baseUrl || '',
            model: ai.model || '',
            hasKey: Boolean(ai.apiKey),
        };
    }

    save(baseUrl, apiKey, model) {
        this.store.data.ai = {
            baseUrl: String(baseUrl || '').trim(),
            apiKey: String(apiKey || '').trim(),
            model: String(model || '').trim(),
        };
        this.store.save();
    }

    async generate(prompt) {
        const ai = this.store.data.ai || {};
        if (!ai.baseUrl || !ai.apiKey || !ai.model) {
            return { ok: false, error: 'AI 未配置（设置 → AI）' };
        }
        const key = String(prompt || '').slice(0, 200);
        if (this.pending.has(key)) return this.pending.get(key);
        const run = (async () => {
            try {
                const url = ai.baseUrl.replace(/\/+$/, '') + '/chat/completions';
                const response = await fetch(url, {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', Authorization: 'Bearer ' + ai.apiKey },
                    body: JSON.stringify({
                        model: ai.model,
                        temperature: 0.8,
                        messages: [
                            { role: 'system', content: SYSTEM },
                            { role: 'user', content: String(prompt || '') },
                        ],
                    }),
                    signal: AbortSignal.timeout(120000),
                });
                if (!response.ok) {
                    return { ok: false, error: 'HTTP ' + response.status };
                }
                const json = await response.json();
                const content = json?.choices?.[0]?.message?.content ?? '';
                if (!content) return { ok: false, error: 'AI 返回为空' };
                return { ok: true, content };
            } catch (error) {
                return { ok: false, error: error?.message || 'AI 请求失败' };
            } finally {
                setTimeout(() => this.pending.delete(key), 1000).unref?.();
            }
        })();
        this.pending.set(key, run);
        return run;
    }
}
