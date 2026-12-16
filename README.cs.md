# Anime přehrávač (AnimeStremerV2)

**Vlastní knihovna anime v prohlížeči.** Webová aplikace: správa titulů a epizod, přehrávání v prohlížeči s titulky a pamatování rozkoukané pozice.

🇬🇧 [English version](README.md)

**Technologie:** ASP.NET Core (.NET 10), Entity Framework Core, ASP.NET Core Identity, SQLite nebo SQL Server, Docker

## Co umí

- katalog titulů s kategoriemi, zemí původu, věkovým hodnocením a vyhledáváním
- sezóny a epizody, nahrávání velkých videí po částech
- import stávající knihovny ze složek na NASu bez kopírování souborů
- přehrávač s titulky ve více jazycích a uložením rozkoukané pozice
- účty a role: správce, tvůrce obsahu, tvůrce titulků, uživatel

## Instalace na Synology NAS

Potřebujete balíček **Container Manager** (DSM 7.2 a novější).

1. Vytvořte složku, například `/volume1/docker/animeplayer`, a nahrajte do ní `docker-compose.yml` a `.env.example`. Samotný přehrávač si NAS stáhne jako hotový obraz.
2. Vytvořte v ní složky `data` (databáze) a `media` (nahraná videa).
3. Zkopírujte `.env.example` jako `.env` a vyplňte e-mail a heslo správce. `PUID` a `PGID` nastavte podle uživatele, kterému složky patří. Do `LIBRARY_PATH` zadejte složku s anime nebo složku nad ní; pokud ji nemáte, vytvořte prázdnou složku `library`.
4. V Container Manageru zvolte **Projekt → Vytvořit**, vyberte složku a použijte připravený `docker-compose.yml`.
5. Otevřete `http://adresa-nasu:8085` a přihlaste se.

Účet správce se vytvoří jen při prvním spuštění. Role dalším uživatelům přidělíte v nabídce **Creator → Users**.

V nabídce **Creator → Library** otevřete složku, ve které máte jednotlivé série, a klikněte na **Anime mám zde, importovat**. Z každé podsložky vznikne série. Sezóna se pozná z názvu složky nebo souboru (`1s`, `S2`, `Season 2`, `2. série`, `S02E05`), takže i složky `Overlord 1s` a `Overlord 2s` se spojí do jedné série. Nové díly se přidávají samy jednou za hodinu, smazané se automaticky nevracejí. Titulky `.ass` a `.ssa` se stejným názvem, jako má video, se připojí automaticky.

Obal série se vezme ze souboru `poster`, `cover` nebo `folder` ve složce s videem. Když tam není, stáhne se podle názvu z databáze AniList, které se přitom pošle jen název série. Vypnete to proměnnou `Library__DownloadCovers: "false"`. Náhledy dílů se vytvářejí z videa na pozadí. Vlastní obrázek série můžete nahrát v její úpravě.

Textové titulky a písma uložené uvnitř MKV se po importu vytáhnou na pozadí. U velké knihovny to chvíli trvá, protože se musí přečíst celé soubory. Obrázkové titulky (PGS, VobSub) podporované nejsou.

Když prohlížeč video nepřehraje, použijte u epizody tlačítko **Nefunguje? Zkusit převést**. Vytvoří se kopie v MP4 ve složce `media`, původní soubor zůstane beze změny. Video v běžném H.264 se jen přebalí, jiné formáty se převádějí a na NASu to může trvat i déle než samotný díl.

Videa se bez přihlášení nepřehrají, registrace je ale otevřená každému, kdo se na adresu dostane. Aplikaci proto nechte v domácí síti nebo za VPN. Když ji dáte za reverzní proxy Synology s HTTPS, nastavte `REVERSE_PROXY=true`.

Zálohujte složky `data` a `media`.

### Aktualizace

V Container Manageru projekt zastavte a zvolte **Akce → Sestavit**. Stáhne se nejnovější obraz, databáze a nahraná videa zůstanou. K určité verzi se vrátíte tak, že v `docker-compose.yml` nahradíte `latest` jejím číslem, například `1.5.1`.

Obraz sestavuje GitHub Actions po každé změně větve `master` a po přidání značky `v*`. Vlastní obraz z upraveného kódu vytvoříte příkazem `docker build -t animeplayer .`, v `docker-compose.yml` pak místo `image` a `pull_policy` použijte `image: animeplayer` a `build: .`.

## Spuštění pro vývoj

Ve výchozím nastavení aplikace používá SQL Server LocalDB:

```powershell
dotnet tool restore
dotnet ef database update --context AnimeDbContext
dotnet run
```

Se SQLite se databáze vytvoří sama:

```powershell
$env:Database__Provider = "Sqlite"
$env:ConnectionStrings__DefaultConnection = "Data Source=anime.db"
dotnet run
```

## Licence

Licence není určena, všechna práva vyhrazena. Kód nelze bez svolení autora šířit ani používat.
