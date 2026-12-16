# Anime přehrávač

Webová aplikace pro vlastní knihovnu videí: správa titulů a epizod, přehrávání v prohlížeči s titulky a pamatování rozkoukané pozice.

**Technologie:** ASP.NET Core (.NET 10), Entity Framework Core, ASP.NET Core Identity, SQLite nebo SQL Server, Docker

## Co umí

- katalog titulů s kategoriemi, zemí původu, věkovým hodnocením a vyhledáváním
- sezóny a epizody, nahrávání velkých videí po částech
- import stávající knihovny ze složek na NASu bez kopírování souborů
- přehrávač s titulky ve více jazycích a uložením rozkoukané pozice
- účty a role: správce, tvůrce obsahu, tvůrce titulků, uživatel

## Instalace na Synology NAS

Potřebujete balíček **Container Manager** (DSM 7.2 a novější).

1. Nahrajte obsah repozitáře do složky, například `/volume1/docker/animeplayer`.
2. Vytvořte v ní složky `data` (databáze) a `media` (nahraná videa).
3. Zkopírujte `.env.example` jako `.env` a vyplňte e-mail a heslo správce. `PUID` a `PGID` nastavte podle uživatele, kterému složky patří. Do `LIBRARY_PATH` zadejte složku s anime, kde každá série má vlastní podsložku; pokud ji nemáte, vytvořte prázdnou složku `library`.
4. V Container Manageru zvolte **Projekt → Vytvořit**, vyberte složku a použijte připravený `docker-compose.yml`.
5. Otevřete `http://adresa-nasu:8085` a přihlaste se.

Účet správce se vytvoří jen při prvním spuštění. Role dalším uživatelům přidělíte v nabídce **Creator → Users**.

Série ze složek načtete v nabídce **Creator → Library**. Sezóna a číslo dílu se poznají z názvu souboru. Titulky `.ass` a `.ssa` se stejným názvem, jako má video, se připojí automaticky.

Video musí umět přehrát prohlížeč. Nejjistější je MP4 s H.264 a AAC, soubory MKV fungují jen v některých prohlížečích a titulky uvnitř MKV se zatím nezobrazí.

Videa se bez přihlášení nepřehrají, registrace je ale otevřená každému, kdo se na adresu dostane. Aplikaci proto nechte v domácí síti nebo za VPN. Když ji dáte za reverzní proxy Synology s HTTPS, nastavte `REVERSE_PROXY=true`.

Zálohujte složky `data` a `media`.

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

This is a demo project. All rights are reserved by the creator. It is illegal to share or use any part of this project without explicit written permission.
