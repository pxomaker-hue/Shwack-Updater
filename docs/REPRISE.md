# Notes de reprise — Shwack Updater

État au **07/12/2026**, commit `49c95f9` (+ cette doc). Arbre propre, 92 tests verts,
exe republié dans `publish\`.

## 1. Historique des commits

| Commit | Contenu |
|---|---|
| `24a8f8d` | Initial : analyse SD, MAJ Hekate/Atmosphère, injection RCM via TegraRcmSmash |
| `29027af` | Thème Switch néon + gestionnaire de homebrews (.nro) |
| `1f359b9` | Icône + publication autonome (single-file) |
| `995e49b` | Applis : liste par découverte de la carte SD (et plus seulement le catalogue) |
| `cdf421f` | Onglet **Firmware** : préparation pour Daybreak (dossier / zip / URL) |
| `65966ad` | **Désinstallation** d'applis (+ ajout de Sigpatches Updater, retiré ensuite) |
| `5972d19` | Retrait de Sigpatches Updater (abandonné depuis 2020) via `RetiredIds` |
| `ebebafb` | Contrôle **sys-patch** dans l'analyse CFW (lecture de `config/sys-patch/log.ini`) |
| `e8deaaf` | Onglet **Modules** (PackageManager) + 90DNS Tester, nxdumptool, CyberFoil au catalogue |
| `49c95f9` | Message sys-patch correct quand le firmware des réglages est dépassé |
| PR #1 | NX Locale Switcher au catalogue (catalogue v7) |
| PR #2 | Onglet **Jeux** : langues des `.nsp` lues sur le PC (`Games/`) |
| (master) | `compiler.bat`. Puis XCI / NSZ / XCZ, titres NACP compressés (FW 21+), jeux installés via **Shwack Export** |

## 2. Points techniques à connaître

### Catalogue d'applis (`Apps/AppCatalog.cs`)
- `CurrentVersion = 9`. Monter ce numéro ajoute les nouvelles entrées par défaut au catalogue
  sauvegardé de l'utilisateur ; `RetiredIds` en retire (ex. `sigpatches-updater`).
- Entrées : id, nom, owner/repo GitHub, regex de l'asset, chemin sur la SD, `ZipEntryPattern`
  si l'asset est un zip, `AllowPrerelease`.
- `ReplacedIds` (id → version) : remplace une entrée enregistrée dont la définition a changé.
  Ex. `dbi` (v9) : DBI d'origine en russe seulement depuis la v6xx → **DBIPatcher** (`rashevskyv/DBIPatcher`) :
  `DBI.nro` + `translation_fr.bin` de la MÊME release, posé à côté sous le nom `translation.bin`
  (`CompanionAssetPattern` / `CompanionFileName`). Traduction et DBI.nro doivent venir de la même release.
- **Avant d'ajouter une appli : vérifier que le dépôt est maintenu** (dernière release récente,
  compatible avec l'Atmosphère courant). Exclus volontairement : `ldn_mitm` (Atmosphère ≤ 1.11.1,
  risque de crash au boot), Tesla Menu (remplacé par Ultrahand), sigpatches statiques (morts).

### Modules (`Packages/PackageManager.cs`)
- Version installée : NACP de l'overlay `.ovl` (format NRO : magic `NRO0` à 0x10, taille à 0x18,
  section ASET, version texte du NACP à +0x3060), sinon manifeste `config/shwack-updater/packages.json`.
- MissionControl n'a pas d'overlay → version via manifeste uniquement, et **doit correspondre à la
  version d'Atmosphère** (avertissement affiché).

### sys-patch (`Sd/SysPatch.cs`, `ShwackService.SysPatchRow`)
- TitleId `420000000000000B`, `atmosphere/contents/<id>/flags/boot2.flag` requis.
- Log : sections `[fs]`, `[es]`, `[ldr]` critiques ; valeurs Patched / Skipped / Disabled / Unpatched.
  Une valeur *Unpatched* critique = les jeux ne démarrent pas → Erreur + « mets sys-patch à jour ».
- Après chaque mise à jour de firmware : **lire ce log en premier** si les jeux ne se lancent plus.

### GitHub
- API non authentifiée : 60 requêtes/heure → erreurs 403 si on scanne beaucoup. Contournement
  possible (pas encore implémenté) : pages web (`/releases/latest`, `/releases/expanded_assets/<tag>`).

### Firmware (`Firmware/FirmwarePrep.cs`)
- Dossier choisi = celui qui contient le plus de `.nca` ; avertissement sous 20 `.nca`.
- Version détectée dans le nom (`\d+\.\d+\.\d+`) ou saisie.
- L'appli **n'écrit jamais le firmware dans l'emuMMC** et **ne contient aucune URL de firmware** :
  l'utilisateur fournit la source, Daybreak installe sur la console.

### Jeux (`Games/`, onglet Jeux)
- Chaîne : `.nsp` (PFS0) → NCA (en-tête AES-XTS avec `header_key`, tweak de secteur **grand-boutiste**)
  → section AES-CTR (clé de zone `key_area_key_application_XX`, ou clé de titre du `.tik` déchiffrée avec
  `titlekek_XX` ; XX = génération − 1) → RomFS → `control.nacp` (langues : bits de `0x302C`, version : `0x3060`).
  Le `.cnmt` de la NCA « meta » donne le type exact (jeu / mise à jour / DLC) et la version.
- Clés : **uniquement le prod.keys de l'utilisateur** (Lockpick_RCM → `sd:/switch/prod.keys`, ou
  `%USERPROFILE%\.switch\prod.keys`, ou le réglage `ProdKeysPath`). Ne jamais embarquer ni télécharger de clés.
- Formats : `.nsp` (PFS0), `.xci` (HEAD à 0x100, ou 0x1100 avec zone de clé ; HFS0 racine → partition `secure`),
  `.nsz`/`.xcz` (NCZ : 0x4000 octets d'origine chiffrés, puis contenu **en clair** compressé zstd, solide ou
  `NCZBLOCK` ; dépendance ZstdSharp.Port, MIT). Un fichier peut contenir plusieurs titres : un par `.cnmt`.
- NACP : depuis FW 21, titres possiblement compressés (`TitlesDataFormat` à 0x3215 = 1 → u16 taille à 0x0,
  DEFLATE brut à 0x2, 32 entrées de 0x300). Offsets vérifiés contre `nacp.h` de libnx.
- Non pris en charge : tickets personnalisés, NCA2/NCA0.

### Jeux installés (Shwack Export)
- Le dossier Nintendo de l'emuMMC est `sd:/emuMMC/SD00/Nintendo` (pas `sd:/Nintendo`). Son contenu est chiffré
  avec une clé propre à la console (NAX0, sd_seed) et les **tickets restent dans la NAND** : illisible depuis le PC.
- Donc un homebrew (`homebrew/shwack-export`, C + libnx) lit sur la console `ns` (liste des jeux, versions
  installées, NACP brut en base64) et écrit `sd:/switch/shwack/installed-games.json`, lu par `InstalledGames`.
- Compilé par `.github/workflows/shwack-export.yml` (image devkitpro/devkita64) à chaque push dans
  `homebrew/shwack-export/`, publié en release `export-v<APP_VERSION>`. **Monter APP_VERSION** dans le Makefile
  pour une nouvelle release. Au catalogue (v8) : le dépôt Shwack-Updater lui-même → toute future release de ce
  dépôt doit contenir `shwack-export.nro`, sinon l'onglet Applis ne trouvera plus l'asset.
- Une clé manquante (`titlekek_13`…) = prod.keys trop ancien : refaire Lockpick_RCM après la MAJ firmware.

### Publication
- Single-file compressé : chercher une chaîne dans l'exe ne marche pas (faux négatif) ; vérifier
  dans `src/Shwack.App/bin/Release/.../Shwack.Core.dll`.
- Compilable et testable sous Linux (session cloud) : `apt install dotnet-sdk-10.0`, puis
  `dotnet test tests/Shwack.Core.Tests -p:EnableWindowsTargeting=true` (la solution WPF compile aussi).
- PowerShell 5.1 ne charge pas une DLL net10 : utiliser un petit projet console (`dotnet run`)
  pour sonder la SD avec Shwack.Core.

## 3. Règles du projet (à respecter)

- Réponses / UI en **français**.
- **Ne jamais réimplémenter l'exploit RCM** : orchestrer TegraRcmSmash uniquement.
- Ne jamais écrire de firmware dans l'emuMMC depuis le PC ; ne pas coder en dur de source de firmware.
- Ne pas intégrer, rechercher ni configurer de **magasins tiers** (shops) ; usage légitime OK
  (ex. serveur AeroFoil pour ses propres dumps).
- Ne jamais proposer de retirer le blocage 90DNS / hosts des serveurs Nintendo.
- Commits en français, terminés par `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`.

## 4. État de la console (référence)

- Hekate 6.5.5, Atmosphère 1.12.2, **emuMMC fichier** (`emuMMC/SD00`), firmware **23.0.1**.
- sys-patch 1.6.3.0 (mis à jour depuis 1.5.6, qui empêchait les jeux de démarrer après la MAJ
  firmware ; ancienne version sauvegardée dans `V:\HACK SWITCH\Sauvegardes`), `boot2.flag` présent.
- Installés et à jour : Ultrahand 2.6.5, sys-clk 2.0.2. Non installés : MissionControl, Status Monitor.
- Daybreak a réinstallé le firmware (thème personnalisé supprimé après un crash post-MAJ).
- hbmenu : **R + Album** = mode applet ; **R + lancer un jeu** = pleine RAM (nécessaire pour certaines applis).
- La lettre de la SD change (D:, F:…) : toujours vérifier avant d'agir.

## 5. À faire / pistes

Côté utilisateur :
- [ ] Mettre le firmware des réglages Shwack à **23.0.1** (il indique encore 20.5.0).
- [ ] Supprimer le `hekate_ctcaer_6.5.5.bin` qui traîne à la racine de la SD.
- [ ] **Faire une sauvegarde NAND** (Hekate → Tools → Backup eMMC : BOOT0/1 + rawnand) — aucune n'existe.

Côté code (idées, rien d'engagé) :
- Repli sans API GitHub (pages web) pour éviter les 403 de limite de débit.
- Afficher la date de dernière release pour repérer les projets abandonnés.
- Contrôle « MissionControl compatible avec l'Atmosphère installé » dans l'analyse CFW.

### Jeux en français (NSP)
- Un jeu se lance dans la langue de la console **si** il la contient. Sinon, le français arrive
  souvent avec la **mise à jour** : installer le NSP d'update (même titleId, suffixe `800`).
- Vérifier les langues côté PC : NxFileViewer, Switch Army Knife (outils PC, hors catalogue Shwack).
- **NX Locale Switcher** (catalogue v7) force la langue/région d'un jeu titre par titre via
  la surcharge de réglages d'Atmosphère, quand le jeu contient le français mais démarre en anglais.
