// Ready pages for the live frame. Only Geist, Geist Mono and Open Sans exist
// inside the engine, and it fetches nothing, so each page is self-contained.
export const pages = [
  {
    id: "menu",
    label: "Menu",
    html: `<style>
  body { margin: 0; padding: 28px 32px; font-family: Geist, sans-serif; background: #fbf7ef; color: #2a1d12; }
  header { display: flex; align-items: baseline; justify-content: space-between; gap: 16px;
           padding-bottom: 14px; border-bottom: 2px solid #2a1d12; }
  h1 { margin: 0; font-size: 30px; font-weight: 800; letter-spacing: -0.02em; }
  header span { font-family: "Geist Mono", monospace; font-size: 12px; color: #8a6a4a; }
  .cols { display: grid; grid-template-columns: repeat(auto-fit, minmax(220px, 1fr)); gap: 8px 36px; margin-top: 18px; }
  h2 { margin: 10px 0 6px; font-size: 12px; letter-spacing: 0.12em; text-transform: uppercase; color: #b4532a; }
  .item { display: flex; align-items: baseline; gap: 8px; padding: 5px 0; font-size: 15px; }
  .item i { flex: 1; border-bottom: 1px dotted #b9a48c; transform: translateY(-4px); }
  .item b { font-weight: 600; }
  .tag { margin-left: 6px; padding: 1px 6px; border-radius: 9px; background: #e6efd9; color: #3f6b2a;
         font-size: 10px; font-weight: 700; }
</style>
<header><h1>Corner Bakery</h1><span>OPEN 7–15</span></header>
<div class="cols">
  <section>
    <h2>Coffee</h2>
    <div class="item"><b>Espresso</b><i></i>2.80</div>
    <div class="item"><b>Flat white</b><i></i>3.90</div>
    <div class="item"><b>Filter</b><i></i>3.20</div>
    <div class="item"><b>Oat latte</b><span class="tag">VEGAN</span><i></i>4.40</div>
  </section>
  <section>
    <h2>Bakery</h2>
    <div class="item"><b>Croissant</b><i></i>3.10</div>
    <div class="item"><b>Cardamom bun</b><i></i>3.60</div>
    <div class="item"><b>Rye loaf</b><i></i>6.50</div>
    <div class="item"><b>Banana bread</b><span class="tag">VEGAN</span><i></i>3.80</div>
  </section>
</div>`,
  },
  {
    id: "article",
    label: "Article",
    html: `<style>
  body { margin: 0; font-family: "Open Sans", sans-serif; background: #fff; color: #1b1c20; }
  .banner { height: 96px; background: linear-gradient(120deg, #1d2b53 0%, #7e2553 55%, #ff9f5a 100%); }
  article { max-width: 560px; margin: -40px auto 0; padding: 22px 26px 30px; background: #fff; }
  .kicker { font-family: Geist, sans-serif; font-size: 11px; font-weight: 700; letter-spacing: 0.14em;
            text-transform: uppercase; color: #7e2553; }
  h1 { margin: 6px 0 10px; font-family: Geist, sans-serif; font-size: 30px; line-height: 1.1;
       font-weight: 800; letter-spacing: -0.025em; }
  .by { font-size: 12px; color: #6b6d75; padding-bottom: 12px; border-bottom: 1px solid #e3e3e8; }
  p { font-size: 15px; line-height: 1.65; margin: 14px 0 0; }
  blockquote { margin: 18px 0 0; padding: 4px 0 4px 16px; border-left: 3px solid #ff9f5a;
               font-family: Geist, sans-serif; font-size: 18px; font-weight: 600; }
</style>
<div class="banner"></div>
<article>
  <div class="kicker">Field notes</div>
  <h1>Watching a murmuration at dusk</h1>
  <div class="by">Field notes · 4 min read</div>
  <p>In winter, starlings gather in their thousands before they roost. The flock turns as one shape, folds, splits and joins again over the reed beds.</p>
  <p>Each bird follows only a few neighbours. No bird leads, but the shape holds for minutes at a time.</p>
  <blockquote>Thousands of birds, and no bird in charge.</blockquote>
  <p>As the light goes, the flock drops low and pours into the reeds in a few seconds.</p>
</article>`,
  },
  {
    id: "receipt",
    label: "Receipt",
    html: `<style>
  body { margin: 0; padding: 28px; font-family: Geist, sans-serif; background: #eef1f6; color: #121521; }
  .card { max-width: 420px; margin: 0 auto; background: #fff; border-radius: 14px;
          box-shadow: 0 10px 30px rgba(18, 21, 33, 0.12); overflow: hidden; }
  .top { display: flex; justify-content: space-between; align-items: center; padding: 18px 22px;
         background: #121521; color: #fff; }
  .top b { font-size: 18px; letter-spacing: -0.01em; }
  .paid { padding: 3px 10px; border-radius: 99px; background: #2fbf71; color: #062b17; font-size: 11px; font-weight: 800; }
  table { width: 100%; border-collapse: collapse; font-size: 14px; }
  td { padding: 10px 22px; border-bottom: 1px solid #eceef3; }
  td:last-child { text-align: right; font-family: "Geist Mono", monospace; }
  .muted td { color: #6b7080; font-size: 13px; }
  .total td { font-size: 18px; font-weight: 800; border-bottom: 0; padding-top: 14px; padding-bottom: 18px; }
  .no { padding: 0 22px 18px; font-family: "Geist Mono", monospace; font-size: 11px; color: #8a8fa0; }
</style>
<div class="card">
  <div class="top"><b>Order 2041</b><span class="paid">PAID</span></div>
  <table>
    <tr><td>Notebook, dot grid</td><td>12.00</td></tr>
    <tr><td>Fineliner pens ×3</td><td>7.50</td></tr>
    <tr><td>Desk lamp</td><td>34.00</td></tr>
    <tr class="muted"><td>Shipping</td><td>4.90</td></tr>
    <tr class="total"><td>Total</td><td>58.40</td></tr>
  </table>
  <div class="no">VISA ···· 0000 · 09 DEC</div>
</div>`,
  },
  {
    id: "departures",
    label: "Departures",
    html: `<style>
  body { margin: 0; padding: 22px 24px; font-family: Geist, sans-serif; background: #0e1116; color: #f2f4f8; }
  h1 { margin: 0 0 14px; font-size: 13px; letter-spacing: 0.16em; text-transform: uppercase; color: #ffcf3f; }
  .row { display: grid; grid-template-columns: 56px 46px 1fr auto; align-items: center; gap: 12px;
         padding: 10px 0; border-top: 1px solid #262b35; font-size: 15px; }
  .time { font-family: "Geist Mono", monospace; font-weight: 500; }
  .line { width: 34px; height: 24px; border-radius: 6px; display: flex; align-items: center;
          justify-content: center; font-weight: 800; font-size: 12px; color: #0e1116; }
  .s1 { background: #4fc3f7; } .s2 { background: #ff8a65; } .s3 { background: #aed581; }
  .dest { font-weight: 600; }
  .dest small { display: block; color: #8b93a3; font-weight: 400; font-size: 12px; }
  .st { font-size: 12px; font-weight: 700; color: #aed581; }
  .late { color: #ff8a65; }
</style>
<h1>Departures · Platform 2</h1>
<div class="row"><span class="time">14:02</span><span class="line s1">S1</span><span class="dest">Harbour<small>via Old Town</small></span><span class="st">On time</span></div>
<div class="row"><span class="time">14:09</span><span class="line s2">S2</span><span class="dest">Airport<small>via Central</small></span><span class="st late">+4</span></div>
<div class="row"><span class="time">14:15</span><span class="line s3">S3</span><span class="dest">University<small>via Park Road</small></span><span class="st">On time</span></div>
<div class="row"><span class="time">14:22</span><span class="line s1">S1</span><span class="dest">Harbour<small>via Old Town</small></span><span class="st">On time</span></div>
<div class="row"><span class="time">14:31</span><span class="line s2">S2</span><span class="dest">Airport<small>via Central</small></span><span class="st">On time</span></div>`,
  },
];
