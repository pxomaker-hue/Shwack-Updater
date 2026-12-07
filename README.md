# Shwack Updater

Application Windows (WPF, .NET 10) pour entretenir une Nintendo Switch sous CFW depuis le PC :
analyse de la carte SD, mise à jour de Hekate / Atmosphère, injection RCM, gestion des
homebrews (.nro) et des modules système, préparation d'un firmware pour Daybreak.

> Pour l'historique, les décisions prises et l'état de la console : voir [docs/REPRISE.md](docs/REPRISE.md).

## Fonctionnalités (onglets)

| Onglet | Rôle |
|---|---|
| **CFW** | Analyse la SD (Hekate, Atmosphère, emuMMC, sys-patch, fichiers parasites…) sous forme de lignes OK / Avertissement / Erreur. Met à jour Hekate et Atmosphère, prépare le payload, injecte Hekate via RCM. |
| **Applis** | Découvre les `.nro` de `switch/`, lit leur version (NACP), compare à la dernière release GitHub du catalogue, installe / met à jour / désinstalle (avec sauvegarde). |
| **Modules** | Modules système et overlays (sys-patch, Ultrahand, sys-clk, MissionControl, Status Monitor) : version installée, dernière version, installation depuis le zip officiel. |
| **Jeux** | Lit sur le PC les langues déclarées par des `.nsp`, `.nsz`, `.xci`, `.xcz` (jeu, mise à jour, DLC) avec le `prod.keys` de l'utilisateur, et dit si le français est inclus ou arrive avec une mise à jour. **Jeux installés** : via l'export du homebrew *Shwack Export* (`homebrew/shwack-export`). Lecture seule. |
| **Firmware** | Prépare un firmware pour Daybreak depuis un dossier, un zip ou une URL **fournie par l'utilisateur** → copie dans `sd:/firmware/<version>/`. L'installation se fait sur la console avec Daybreak. |

## Compiler, tester, publier

**Le plus simple : double-cliquer sur `compiler.bat`** (à la racine du dépôt). Il vérifie que Shwack est fermé,
fait un `git pull`, compile, lance les tests puis publie `publish\Shwack.App.exe`, et s'arrête à la première erreur.
`compiler.bat nopull` saute le `git pull`.

À la main :

```powershell
dotnet build ShwackUpdater.sln
dotnet test tests/Shwack.Core.Tests
dotnet publish src/Shwack.App -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o publish
```

- La publication produit `publish\Shwack.App.exe` (un seul fichier, autonome) ; le raccourci du bureau pointe dessus.
- `publish\tools\` (injecteur + pilote) reste à côté de l'exe, non compressé.
- **Fermer l'appli avant de republier**, sinon l'exe est verrouillé.

## Architecture

```
src/Shwack.Core/          Logique métier, sans UI (testée)
  ShwackService.cs        Façade utilisée par l'UI (CreateDefault, AnalyzeAsync, Update*, Install*, Inject*…)
  Settings.cs             %APPDATA%\ShwackUpdater\settings.json (dossiers payload/sauvegardes, firmware emuMMC…)
  Releases/               Client GitHub (releases, assets, SHA-256) + cache disque (%LOCALAPPDATA%\ShwackUpdater\cache)
  Deploy/                 Deployer (zip → SD, écriture via fichier temporaire, vérif SHA-256), Backup (zip daté)
  Versions/               Lecture des versions Hekate, Atmosphère, NRO/NACP
  Sd/                     Détection de la SD, inspection sys-patch (log.ini, boot2.flag)
  Apps/                   Catalogue d'applis (+ migration par version), scan / MAJ / désinstallation des .nro
  Packages/               Catalogue et installation des modules système, manifeste config/shwack-updater/packages.json
  Firmware/               Préparation de firmware pour Daybreak
  Games/                  Lecture des .nsp (PFS0 → NCA → control.nacp / .cnmt) pour les langues d'un jeu
  Rcm/                    Détection de la console en RCM, lancement de TegraRcmSmash
src/Shwack.App/           UI WPF (MainWindow, thème Switch néon), outils tiers dans tools/
homebrew/shwack-export/   Homebrew console (C, libnx) : exporte jeux installés + NACP ; compilé et publié par GitHub Actions
tests/Shwack.Core.Tests/  xUnit (110 tests)
```

### Principes de sécurité du code

- **Sauvegarde avant toute écriture** sur la SD (zip daté dans `BackupDir`).
- **Gardes de chemin sur le chemin résolu** (`Path.GetFullPath`), jamais sur le texte : bloque `switch/../bootloader/…`.
- Les modules ne peuvent écrire que sous `atmosphere/contents/`, `atmosphere/exefs_patches/`, `switch/`, `config/` ; un fichier de `config/` existant n'est jamais écrasé.
- Désinstallation limitée aux `.nro` sous `switch/`.

## Composants tiers

L'injection RCM est **déléguée à TegraRcmSmash** (rajkosto) ; l'appli n'implémente pas l'exploit.
Détails et licences : [src/Shwack.App/tools/NOTICE.txt](src/Shwack.App/tools/NOTICE.txt).
