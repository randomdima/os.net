namespace UiDemo;

/// <summary>The page the demo renders into: its style sheet, and the container the root component fills.</summary>
public static class DemoShell
{
    public const string Html = """
        <!DOCTYPE html>
        <html><head><style>
        body { margin: 0; font-family: sans-serif; font-size: 14px; background: #eef1f6; color: #111827; }
        h3 { margin: 0 0 12px 0; font-size: 15px; }
        p { margin: 0 0 12px 0; }
        button { appearance: none; padding: 5px 12px; border: 1px solid #cbd5e1; border-radius: 6px; background: #ffffff; color: #111827; font-size: 13px; cursor: pointer; transition: background-color 120ms; }
        button:hover { background: #f1f5f9; }
        button:active { background: #e2e8f0; }
        button:disabled { color: #9ca3af; background: #f8fafc; cursor: not-allowed; }
        button:focus-visible, .tabs:focus-visible, .switch:focus-visible, .slider:focus-visible, .foldhead:focus-visible, .pad:focus-visible { outline: 2px solid #6366f1; outline-offset: 2px; }
        .primary { background: #4f46e5; border-color: #4f46e5; color: #ffffff; }
        .primary:hover { background: #4338ca; }
        .primary:disabled { background: #a5b4fc; border-color: #a5b4fc; color: #eef2ff; }
        .danger { background: #dc2626; border-color: #dc2626; color: #ffffff; }
        .danger:hover { background: #b91c1c; }
        .danger:disabled { background: #fca5a5; border-color: #fca5a5; color: #fef2f2; }
        .muted { color: #6b7280; font-size: 12px; }
        .grow { flex-grow: 1; }

        .demo { display: flex; flex-direction: column; height: 100vh; }
        header { display: flex; align-items: center; gap: 16px; padding: 10px 20px; background: #111827; color: #f9fafb; }
        .brand { font-weight: bold; font-size: 16px; }
        .hint { flex-grow: 1; color: #9ca3af; font-size: 12px; }
        .current { color: #a5b4fc; }
        .tabpanel { display: flex; flex-direction: column; flex-grow: 1; min-height: 0; }
        .tabs { display: flex; flex-shrink: 0; gap: 4px; padding: 8px 20px 0 20px; overflow-x: auto; overflow-y: hidden; background: #ffffff; border-bottom: 1px solid #d1d5db; }
        .tab { flex-shrink: 0; padding: 8px 16px; white-space: nowrap; border-bottom: 3px solid transparent; color: #4b5563; cursor: pointer; transition: color 150ms, border-bottom-color 150ms; }
        .tab:hover { color: #111827; background: #f3f4f6; }
        .tab.active { color: #4f46e5; border-bottom-color: #4f46e5; font-weight: bold; }
        .tabbody { flex-grow: 1; min-height: 0; overflow: auto; touch-action: pan-y; }
        .page { padding: 16px 20px; animation: appear 180ms ease-out; }
        @keyframes appear { from { opacity: 0; transform: translateY(6px); } to { opacity: 1; transform: none; } }

        .split { display: flex; gap: 16px; align-items: flex-start; }
        .column { display: flex; flex-direction: column; gap: 16px; }
        .card { background: #ffffff; border: 1px solid #e5e7eb; border-radius: 10px; padding: 16px; margin-bottom: 16px; }
        .column .card { margin-bottom: 0; }
        .side { width: 300px; }
        .cardhead { display: flex; justify-content: space-between; align-items: center; margin-bottom: 12px; }
        .cardhead h3 { margin: 0; }

        .cards { display: flex; flex-wrap: wrap; gap: 16px; margin-bottom: 16px; }
        .stat { flex: 1 1 150px; margin-bottom: 0; transition: transform 150ms; }
        .stat:hover { transform: translateY(-3px); }
        .label { color: #6b7280; font-size: 12px; }
        .figure { font-size: 26px; font-weight: bold; margin: 4px 0; }
        .unit { font-size: 14px; color: #6b7280; font-weight: normal; }
        .badge { display: inline-block; padding: 1px 8px; border-radius: 10px; font-size: 12px; }
        .badge.up { background: #dcfce7; color: #166534; }
        .badge.down { background: #fee2e2; color: #991b1b; }
        .badge.plan { background: #e0e7ff; color: #3730a3; margin: 8px 0; }
        .bars { display: flex; align-items: flex-end; gap: 3px; height: 40px; margin-top: 10px; }
        .bar { flex-grow: 1; background: #a5b4fc; border-radius: 2px 2px 0 0; }
        .bar:hover { background: #4f46e5; }
        .meter { display: flex; align-items: center; gap: 12px; margin-bottom: 10px; }
        .meterlabel { width: 70px; color: #374151; }
        .meterpct { width: 44px; text-align: right; color: #374151; }
        .track { flex-grow: 1; height: 10px; border-radius: 5px; background: #e5e7eb; overflow: hidden; }
        .fill { height: 10px; background: #22c55e; transform-origin: 0 50%; transition: transform 400ms ease-out, background-color 400ms; }
        .fill.warm { background: #f59e0b; }
        .fill.hot { background: #ef4444; }
        .feed { display: flex; gap: 10px; padding: 8px 0; border-bottom: 1px solid #f3f4f6; }
        .avatar { width: 32px; height: 32px; border-radius: 50%; color: #ffffff; font-size: 12px; font-weight: bold; line-height: 32px; text-align: center; flex-shrink: 0; }
        .avatar.big { width: 64px; height: 64px; line-height: 64px; font-size: 22px; background: #4f46e5; margin: 0 auto 8px auto; }

        .field { margin-bottom: 14px; }
        .field label { display: block; margin-bottom: 4px; font-size: 12px; font-weight: bold; color: #374151; }
        .field label.inline { display: inline; margin-left: 6px; font-weight: normal; font-size: 14px; }
        .fieldrow { display: flex; gap: 16px; }
        .input { appearance: none; box-sizing: border-box; width: 100%; padding: 7px 9px; border: 1px solid #cbd5e1; border-radius: 6px; background: #ffffff; font-size: 14px; color: #111827; transition: border-color 120ms; }
        .input:focus { border-color: #6366f1; outline: 2px solid #c7d2fe; }
        .input.invalid { border-color: #dc2626; }
        textarea.input { height: 64px; }
        .error { color: #dc2626; font-size: 12px; margin-top: 4px; }
        .plans { display: flex; gap: 10px; }
        .field label.plancard { display: flex; flex-direction: column; gap: 2px; flex: 1 1 0; margin: 0; padding: 10px; border: 2px solid #e5e7eb; border-radius: 8px; font-weight: normal; cursor: pointer; transition: border-color 150ms; }
        .plancard:hover { border-color: #a5b4fc; }
        .plancard.chosen { border-color: #4f46e5; background: #eef2ff; }
        .price { font-size: 18px; color: #111827; }
        .stepper { display: flex; align-items: center; gap: 8px; }
        .count { width: 32px; text-align: center; font-weight: bold; }
        .chips { display: flex; flex-wrap: wrap; gap: 6px; }
        .field label.chip, .chip { display: inline-block; margin: 0; padding: 4px 12px; border: 1px solid #cbd5e1; border-radius: 14px; font-weight: normal; font-size: 13px; color: #374151; cursor: pointer; }
        .chip.on { background: #4f46e5; border-color: #4f46e5; color: #ffffff; }
        .chip:focus-within { outline: 2px solid #6366f1; }
        .chip.small { padding: 1px 8px; font-size: 11px; }
        .sr { appearance: none; width: 0; height: 0; margin: 0; padding: 0; border: none; }
        .field label.spread { display: flex; justify-content: space-between; }
        .counter { font-weight: normal; color: #6b7280; }
        .counter.over { color: #dc2626; font-weight: bold; }
        .actions { display: flex; align-items: center; gap: 8px; }
        .actions.end { justify-content: flex-end; }
        .notice { margin-top: 12px; padding: 10px; border-radius: 6px; background: #dcfce7; color: #166534; }
        .profile { text-align: center; }
        .pname { font-size: 18px; font-weight: bold; }
        .pbio { color: #374151; margin-top: 8px; white-space: pre-wrap; }

        .toolbar { display: flex; flex-wrap: wrap; align-items: center; gap: 10px; margin-bottom: 12px; }
        .toolbar .input { width: 200px; }
        .segmented { display: flex; }
        .seg { border-radius: 0; margin-left: -1px; }
        .seg:first-child { border-radius: 6px 0 0 6px; }
        .seg:last-child { border-radius: 0 6px 6px 0; }
        .seg.on { background: #4f46e5; border-color: #4f46e5; color: #ffffff; }
        .grid { border: 1px solid #e5e7eb; border-radius: 8px; overflow: hidden; }
        .gridrow { display: flex; align-items: center; padding: 7px 10px; border-top: 1px solid #f3f4f6; cursor: pointer; }
        .gridrow:hover { background: #f9fafb; }
        .gridrow.picked { background: #eef2ff; }
        .gridrow.current { background: #e0e7ff; }
        .gridrow.head { border-top: none; background: #f9fafb; font-weight: bold; color: #374151; font-size: 12px; cursor: default; }
        .sortable { cursor: pointer; }
        .sortable:hover { color: #4f46e5; }
        .c-check { width: 30px; }
        .c-name { width: 120px; }
        .c-kind { width: 80px; color: #4b5563; }
        .c-cpu { width: 120px; }
        .c-memory { width: 110px; text-align: right; padding-right: 20px; }
        .c-status { flex-grow: 1; }
        .minibar { display: inline-block; height: 6px; margin-right: 6px; border-radius: 3px; background: #a5b4fc; }
        .dot { display: inline-block; width: 8px; height: 8px; margin-right: 6px; border-radius: 50%; }
        .dot.healthy { background: #22c55e; }
        .dot.degraded { background: #f59e0b; }
        .dot.down { background: #ef4444; }
        .empty { padding: 20px; text-align: center; color: #6b7280; }
        .pager { display: flex; flex-wrap: wrap; align-items: center; gap: 4px; margin-top: 12px; }
        .pagebtn.on { background: #4f46e5; border-color: #4f46e5; color: #ffffff; }
        .pager .muted { margin-left: 12px; }
        .kv { display: flex; justify-content: space-between; padding: 6px 0; border-bottom: 1px solid #f3f4f6; }
        .details .pname { margin-bottom: 8px; }
        .lastaction { margin-top: 12px; }

        .fold { border: 1px solid #e5e7eb; border-radius: 8px; margin-bottom: 8px; overflow: hidden; }
        .foldhead { padding: 10px 12px; cursor: pointer; font-weight: bold; }
        .foldhead:hover { background: #f9fafb; }
        .chevron { display: inline-block; margin-right: 8px; color: #6b7280; transition: transform 200ms; }
        .open .chevron { transform: rotate(90deg); }
        .foldbody { padding: 0 12px 12px 32px; color: #374151; animation: appear 180ms ease-out; }
        .switchrow { display: flex; align-items: center; padding: 8px 0; border-bottom: 1px solid #f3f4f6; }
        .switch { width: 40px; height: 22px; border-radius: 11px; background: #d1d5db; cursor: pointer; transition: background-color 200ms; }
        .switch.on { background: #22c55e; }
        .knob { width: 18px; height: 18px; margin: 2px; border-radius: 50%; background: #ffffff; transition: transform 200ms ease-in-out; }
        .switch.on .knob { transform: translateX(18px); }
        .sliderrow { display: flex; align-items: center; gap: 12px; margin-bottom: 12px; }
        .slider { display: flex; flex-grow: 1; gap: 2px; height: 18px; padding: 2px; border-radius: 4px; cursor: pointer; }
        .notch { flex-grow: 1; background: #e5e7eb; border-radius: 2px; }
        .notch.lit { background: #6366f1; }
        .notch:hover { transform: scaleY(1.3); }
        .swatches { display: flex; gap: 8px; margin-bottom: 12px; }
        .swatch { width: 28px; height: 28px; border-radius: 6px; cursor: pointer; transition: transform 120ms; }
        .swatch:hover { transform: scale(1.15); }
        .colourbox { padding: 18px; border-radius: 8px; text-align: center; font-family: monospace; transition: background-color 150ms; }
        .toasts { position: fixed; right: 20px; bottom: 20px; width: 300px; }
        .toastitem { display: flex; justify-content: space-between; align-items: center; margin-top: 8px; padding: 10px 12px; border-radius: 8px; background: #111827; color: #f9fafb; animation: slidein 250ms ease-out; }
        @keyframes slidein { from { opacity: 0; transform: translateX(40px); } to { opacity: 1; transform: none; } }
        .close { padding: 0 6px; border: none; background: transparent; color: #9ca3af; font-size: 16px; }
        .close:hover { background: transparent; color: #ffffff; }
        .overlay { position: fixed; left: 0; top: 0; right: 0; bottom: 0; display: flex; align-items: center; justify-content: center; background: rgba(17, 24, 39, 0.55); animation: fade 150ms; }
        @keyframes fade { from { opacity: 0; } to { opacity: 1; } }
        .modal { box-sizing: border-box; width: 380px; max-width: 92vw; padding: 20px; border-radius: 12px; background: #ffffff; animation: pop 180ms ease-out; }
        @keyframes pop { from { transform: scale(0.92); } to { transform: none; } }

        .pad { position: relative; height: 420px; touch-action: none; border: 2px dashed #cbd5e1; border-radius: 10px; background: #f8fafc; cursor: crosshair; transition: border-color 150ms; }
        .pad.inside { border-color: #6366f1; }
        .padtext { padding: 14px; color: #6b7280; }
        .padstats { position: absolute; left: 14px; bottom: 12px; display: flex; gap: 18px; color: #374151; font-family: monospace; }
        .keycap { position: absolute; right: 16px; top: 14px; padding: 6px 12px; border: 1px solid #cbd5e1; border-bottom-width: 3px; border-radius: 6px; background: #ffffff; font-family: monospace; font-size: 16px; animation: pop 120ms; }
        .dotmark { position: fixed; width: 6px; height: 6px; border-radius: 50%; background: #4f46e5; pointer-events: none; }
        .log { height: 420px; overflow: auto; font-family: monospace; font-size: 12px; white-space: pre; }
        .logline { padding: 2px 0; border-bottom: 1px solid #f3f4f6; }

        .wide { width: 420px; }
        .articlebox { display: flex; gap: 16px; }
        .toc { display: flex; flex-direction: column; gap: 2px; width: 140px; flex-shrink: 0; }
        .toclink { padding: 5px 8px; border-radius: 6px; color: #4f46e5; text-decoration: none; }
        .toclink:hover { background: #eef2ff; }
        .toclink.inline { padding: 0; }
        .toclink:focus-visible, .totop:focus-visible, .article:focus-visible, .messages:focus-visible, .strip:focus-visible { outline: 2px solid #6366f1; outline-offset: 2px; }
        .article { flex-grow: 1; height: 600px; overflow: auto; padding-right: 12px; }
        .section { padding: 4px 10px 12px 10px; border-left: 3px solid transparent; transition: border-left-color 300ms, background-color 300ms; }
        .section:target { border-left-color: #4f46e5; background: #f5f7ff; }
        h4 { margin: 8px 0; font-size: 16px; }
        .section p { line-height: 22px; color: #374151; }
        .totop { font-size: 12px; color: #6b7280; }
        .messages { height: 150px; overflow-y: auto; padding: 4px; border: 1px solid #e5e7eb; border-radius: 8px; background: #f9fafb; }
        .message { max-width: 280px; margin: 4px 0; padding: 6px 10px; border-radius: 10px; background: #ffffff; border: 1px solid #e5e7eb; font-size: 13px; }
        .message.mine { margin-left: auto; background: #4f46e5; border-color: #4f46e5; color: #ffffff; }
        .message:target { outline: 2px solid #f59e0b; }
        .actions.top { margin: 8px 0 4px 0; }
        .actions.top .input { flex: 1 1 0; width: auto; }
        .actions.top button { flex-shrink: 0; white-space: nowrap; }
        .strip { display: flex; gap: 8px; overflow-x: auto; overflow-y: hidden; padding-bottom: 8px; }
        .tile { width: 60px; height: 60px; flex-shrink: 0; border-radius: 8px; color: #ffffff; font-size: 22px; font-weight: bold; line-height: 60px; text-align: center; }
        .outer { height: 120px; overflow: auto; padding: 8px; border: 1px solid #e5e7eb; border-radius: 8px; }
        .inner { height: 64px; overflow: auto; margin: 8px 0; padding: 0 8px; border: 1px solid #a5b4fc; border-radius: 6px; background: #eef2ff; }
        .innerline { padding: 2px 0; font-size: 13px; }

        @media (max-width: 960px) {
            .split { flex-direction: column; align-items: stretch; }
            .side, .wide { width: auto; }
            .split > .card, .split > div > .card:last-child { margin-bottom: 0; }
        }
        @media (max-width: 640px) {
            header { gap: 12px; padding: 10px 12px; }
            .brand { flex-grow: 1; }
            .hint { display: none; }
            .tabs { gap: 0; padding: 4px 4px 0 4px; }
            .tab { padding: 8px 9px; }
            .page { padding: 12px; }
            .card { padding: 12px; }
            .split, .column, .cards { gap: 12px; }
            .cards { margin-bottom: 12px; }
            .fieldrow { flex-direction: column; gap: 0; }
            .plans { flex-direction: column; }
            .field label.plancard { flex: none; }
            .toolbar .input { flex: 1 1 100%; width: auto; }
            .c-kind, .c-memory { display: none; }
            .c-name, .c-cpu { width: 100px; }
            .articlebox { flex-direction: column; }
            .toc { flex-direction: row; flex-wrap: wrap; width: auto; }
            .article { height: 60vh; }
            .message { max-width: 75%; }
            .pad { height: 300px; }
            .log { height: 240px; }
            .toasts { left: 12px; right: 12px; bottom: 12px; width: auto; }
        }
        @media (max-height: 500px) {
            .demo { height: auto; }
            .tabbody { overflow: visible; }
            header { padding-top: 6px; padding-bottom: 6px; }
            .brand { flex-grow: 1; }
            .hint { display: none; }
            .tab { padding-top: 6px; padding-bottom: 6px; }
            .pad, .log { height: 240px; }
            .article { height: 300px; }
        }
        </style></head>
        <body><div id="app"></div></body></html>
        """;
}
