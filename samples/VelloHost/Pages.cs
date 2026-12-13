// SPDX-License-Identifier: Apache-2.0
internal static class Pages
{
    public const string Face = """
        <style>
        body {margin:0;user-select:none;background:#ff663b;color:#151925;font:28px 'Geist Mono'}
        main {position:absolute;inset:18px;border:4px solid #151925;padding:22px}
        b {display:block;font: bold 94px sans-serif;letter-spacing:-4px}
        footer {position:absolute;bottom:22px;right:26px}
        </style>
        <main>FLIGHT LOG / 01<b>Starling</b>
        <svg width="536" height="190" viewBox="0 0 536 190">
        <circle cx="411" cy="88" r="84" fill="#ffe7a9"/>
        <path fill="#151925" d="M10 180L236 37L330 92L512 15L341 149L240 103Z"/>
        <path fill="#151925" d="M175 168L238 121L323 162L241 145Z"/>
        </svg><footer>01 / DAY</footer></main>
        <script>
        document.body.onclick = () => {
          const footer = document.querySelector('footer');
          const dusk = footer.textContent === '01 / DAY';
          document.body.style.background = dusk ? '#79c2ff' : '#ff663b';
          footer.textContent = dusk ? '02 / DUSK' : '01 / DAY';
        };
        </script>
        """;

    public const string Hud = """
        <style>
        body {margin:0;user-select:none;color:#ecf4ff;font:16px 'Geist Mono'}
        header {position:absolute;left:24px;top:28px}
        div {position:absolute;right:20px;top:18px;width:130px;line-height:40px;
             text-align:center;background:#ff663b;color:#101623;border-radius:5px}
        </style>
        <header>ORBIT / 01</header><div>Switch sky</div>
        <script>
        document.querySelector('div').onclick = function() {
          const dusk = this.textContent !== 'Dusk';
          this.style.background = dusk ? '#79c2ff' : '#ff663b';
          this.textContent = dusk ? 'Dusk' : 'Switch sky';
          document.querySelector('header').textContent = dusk ? 'ORBIT / 02' : 'ORBIT / 01';
        };
        </script>
        """;
}
