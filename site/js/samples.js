// Sample documents for the two-engine comparison. Each uses only the fonts
// built into the Starling module, which the page also gives the iframe.
export const samples = {
  ticket: `<style>
  body { margin: 0; padding: 32px 24px; font-family: Geist, sans-serif;
         background: #f4f2ed; color: #15161a; }
  .ticket { display: flex; max-width: 560px; margin: 0 auto;
            background: #fff; border: 1px solid #15161a; border-radius: 16px;
            overflow: hidden; }
  .main { flex: 1; padding: 22px 24px; }
  .stub { width: 132px; padding: 22px 18px; border-left: 2px dashed #15161a;
          background: linear-gradient(160deg, #1d58d8, #6fa8dc 60%, #f6b26b);
          color: #fff; }
  .route { display: flex; align-items: center; gap: 14px; }
  .code { font-size: 44px; font-weight: 800; letter-spacing: -0.03em; }
  .line { flex: 1; height: 2px; background: #15161a; }
  .city { display: flex; justify-content: space-between; color: #6a6b73;
          font-size: 13px; }
  dl { display: grid; grid-template-columns: repeat(3, 1fr); gap: 12px;
       margin: 22px 0 0; }
  dt { font-size: 11px; text-transform: uppercase; letter-spacing: 0.08em;
       color: #6a6b73; }
  dd { margin: 2px 0 0; font-family: "Geist Mono", monospace;
       font-size: 18px; font-weight: 600; }
  .stub b { display: block; font-size: 30px; font-weight: 800; }
  .stub span { font-size: 12px; letter-spacing: 0.08em; text-transform: uppercase; }
  .seat { margin-top: 26px; transform: rotate(-6deg); padding: 6px 8px;
          border: 2px solid #fff; border-radius: 6px; text-align: center; }
</style>

<div class="ticket">
  <div class="main">
    <div class="route">
      <span class="code">LIS</span><span class="line"></span>
      <span class="code">OSL</span>
    </div>
    <div class="city"><span>Lisbon</span><span>Oslo</span></div>
    <dl>
      <div><dt>Flight</dt><dd>VT 2041</dd></div>
      <div><dt>Boards</dt><dd>06:35</dd></div>
      <div><dt>Gate</dt><dd>B17</dd></div>
    </dl>
  </div>
  <div class="stub">
    <span>Group</span><b>2</b>
    <div class="seat"><span>Seat</span><b>14C</b></div>
  </div>
</div>
`,

  grid: `<style>
  body { margin: 0; padding: 28px; font-family: Geist, sans-serif;
         background: #15161a; color: #f4f2ed; }
  .grid { display: grid; grid-template-columns: repeat(4, minmax(0, 1fr));
          grid-auto-rows: 92px; gap: 10px; }
  .grid div { display: flex; align-items: flex-end; padding: 10px;
              border-radius: 10px; font-size: 12px; font-weight: 600;
              overflow: hidden; }
  .a { grid-column: span 2; grid-row: span 2; font-size: 28px !important;
       background: radial-gradient(circle at 30% 30%, #f6b26b, #d0571f); }
  .b { background: #1d58d8; }
  .c { background: linear-gradient(90deg, #93c47d, #6fa8dc); color: #15161a; }
  .d { grid-row: span 2; background: repeating-linear-gradient(45deg,
       #f4f2ed 0 8px, #d9d5cb 8px 16px); color: #15161a; }
  .e { background: #f4f2ed; color: #15161a; transform: rotate(-4deg); }
  .f { grid-column: span 2; border: 2px solid #f4f2ed; }
  .g { background: conic-gradient(from 90deg, #1d58d8, #93c47d, #f6b26b, #1d58d8); }
  .h { grid-column: span 3; background: #44454d;
       font-family: "Geist Mono", monospace; font-weight: 400 !important; }
</style>

<div class="grid">
  <div class="a">grid</div>
  <div class="b">fill</div>
  <div class="c">linear</div>
  <div class="d">stripes</div>
  <div class="e">rotate</div>
  <div class="f">border</div>
  <div class="g">conic</div>
  <div class="h">span 3</div>
</div>
`,

  type: `<style>
  body { margin: 0; padding: 30px 32px; font-family: Geist, sans-serif;
         background: #fff; color: #15161a; }
  .big { font-size: 112px; line-height: 0.9; font-weight: 800;
         letter-spacing: -0.05em; }
  .weights { display: flex; flex-wrap: wrap; gap: 6px 18px; margin: 18px 0;
             font-size: 22px; }
  p { max-width: 34em; font-size: 16px; line-height: 1.6; color: #44454d; }
  .mono { font-family: "Geist Mono", monospace; font-size: 14px;
          padding: 12px 14px; background: #f4f2ed; border-left: 3px solid #1d58d8; }
  .sans { font-family: "Open Sans", sans-serif; }
  h2 { margin: 28px 0 0; font-size: 13px; text-transform: uppercase;
       letter-spacing: 0.12em; color: #6a6b73; }
</style>

<div class="big">Aa Gg</div>
<div class="weights">
  <span style="font-weight: 300">Light</span>
  <span style="font-weight: 400">Regular</span>
  <span style="font-weight: 500">Medium</span>
  <span style="font-weight: 600">Semibold</span>
  <span style="font-weight: 700">Bold</span>
  <span style="font-weight: 800">Heavy</span>
</div>
<p>The quick brown fox jumps over the lazy dog. Pack my box with five dozen
liquor jugs. Sphinx of black quartz, judge my vow. How vexingly quick daft
zebras jump.</p>
<div class="mono">0123456789 {}[]() &lt;= &gt;= != === -&gt; www</div>
<h2>Open Sans</h2>
<p class="sans">The quick brown fox jumps over the lazy dog. Pack my box with
five dozen liquor jugs.</p>
<h2>Sizes</h2>
<p style="font-size: 12px">12px The quick brown fox jumps over the lazy dog.</p>
<p style="font-size: 20px">20px The quick brown fox jumps over the lazy dog.</p>
<p style="font-size: 32px; line-height: 1.2">32px The quick brown fox jumps.</p>
`,
};
