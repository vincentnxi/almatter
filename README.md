<p align="center">
  <img src="app/Almatter.App/Assets/almatter-logo.png" alt="Almatter logo" width="96">
</p>

<h1 align="center">Almatter</h1>

<p align="center">
  A lightweight native desktop client for <a href="https://mattermost.com">Mattermost</a>, Windows first.<br>
  Shared Rust core, Avalonia UI.
</p>

<p align="center">
  <b>English</b> · <a href="#francais">Français</a>
</p>

---

<a id="english"></a>

Almatter is a personal, independent Mattermost client. It exists because the official
desktop app is an Electron wrapper that routinely uses 500–600 MB of memory; Almatter
aims to do the everyday work — reading, writing, threads, search, notifications — in a
fraction of that, and to stay usable on older machines.

> **Status: early pre-release (0.31.3).** It is used daily, but expect rough edges.
> Runs on **Windows** and, since 0.29.0, on **Linux** (AppImage).
> The interface is available **in English and French**, switchable in the settings.

## Features

- **Fast channel switching** — messages are cached locally (SQLite), so a channel opens
  instantly from the cache and then catches up with the server. Scrolling up past the
  top loads the older messages, back to the channel's start.
- **Real-time updates** over WebSocket: new messages, edits, reactions, typing indicators,
  presence, and read state synced with your other devices.
- **Messaging** — Markdown rendering with a formatting toolbar, edit and delete, threads
  in a side panel (opened from the reply button or, as an option, a click on the message), reactions and an emoji picker, `@mentions` with autocomplete, pinned
  messages, a channel's member list, its header and bookmarks, and a panel listing the
  files shared in it.
- **Attachments** — attach files, drag them onto the window, or paste images and files
  straight into the composer, with a progress bar while they upload. Pasting from a web page keeps its links, and so does copying message text. A selection runs across all the paragraphs, lists and code of a message, word by word after a double click.
- **Pictures** — a message's pictures can be folded away, GIFs play on a click (one at a
  time), and a picture whose address is in the text (such as a Giphy GIF) shows under it.
- **Link previews**, each one foldable, with a setting to turn them all off.
- **Colored names** — each person's name takes a shade of their avatar, readable in every
  theme; a setting puts them all back in the text color.
- **Search** messages, find a conversation by name from the sidebar (Ctrl+K), browse and
  join channels, start direct messages.
- **Favorites** — drag a channel or conversation into Favorites, at the place you choose,
  or use its right-click menu. The favorites themselves are shared with your other
  Mattermost apps; their order is kept on each device.
- **Offline outbox** — messages written while disconnected are queued and sent when the
  connection comes back.
- **Several servers** — add another server from the menu under the team name at the top
  of the sidebar. Every server stays connected: its notifications, sounds and unread
  badge arrive while another one is on screen, and each keeps its own cache.
- **Windows integration** — notifications from the notification area (a message, or a
  reaction someone put on one of yours) — the ones meant for you (mentions, private
  messages, replies in your threads, links to your messages, reactions) marked 🔔, with a
  green @ or speech-bubble badge on the sender's picture, and the only ones that make a sound (the system's or one of six of Almatter's own), unless you ask for a sound on every message, and no notification at all while your status is "do not disturb" — an unread badge on the taskbar icon, a title bar that
  follows the theme.
- **Linux integration** — the same notifications (marks, badge, sound, click to open the
  message) through the desktop's notification service, the session kept in the desktop's
  keyring, colour emoji.
- **Appearance** — light and dark themes (or follow Windows), six accent colours, a
  reduced-contrast mode, eleven named colour themes (Aube and Crépuscule on a gradient, Salon in
  slate greys, light or dark, Nord, Escale in navy and tangerine, Cardamome, Automne in warm fog greys with a rust, gold or moss accent, Papier in warm paper and stone greys, Graphite, light with a dark sidebar or dark, Sapin in pine greens and copper, light with a pine sidebar or dark, Cadran, light or dark grey with an anthracite sidebar and controls in relief), message text size set to the half point, a choice
  between the official client's Open Sans, Lato, IBM Plex Sans and the system UI font, and between the
  system's emoji and Twemoji. A "new" line marks where the unread messages start, and
  messages that mention you stand out. The settings open in a window of their own, where
  you can also change your first name, last name and nickname.

### Not supported (yet)

- Sign-in with **multi-factor authentication or SSO** (GitLab, SAML, Office 365…).
  Only username/e-mail and password work today.
- Several teams on one server, calls, boards, playbooks and plugins.
- macOS — see [Other platforms](#other-platforms-en).

## Install

### Windows

**Requirements:** Windows 10 or 11, 64-bit (x64).

1. Download `Almatter-Setup-<version>.exe` from the
   [Releases page](https://github.com/vincentnxi/almatter/releases).
2. Run it. Almatter installs for your user only and needs no administrator rights.

Nothing else needs to be installed: Almatter is compiled ahead of time into native code
and brings what it needs with it.

> The installer is not code-signed yet, so Windows SmartScreen may warn about an
> unknown publisher. Choose *More info → Run anyway* to continue.

**Updates install themselves.** When a new version is out, Almatter downloads it in the
background, checks that it is signed by its author, and the banner above the
conversation offers *Restart to update*: one click, and Almatter closes, updates and
comes back on its own, without the SmartScreen warning. Versions released before this
feature only point to the release page: install the newer one by hand once, as below.

Running a newer installer over the existing install also works, as before.

**Uninstalling** from Windows Settings removes the program and asks whether to also
delete your data (saved sign-in, settings, cached messages). That data lives in
`%LOCALAPPDATA%\Almatter`.

### Linux

**Requirements:** a 64-bit (x86-64) distribution from Ubuntu 22.04, Debian 12, Fedora 35,
Linux Mint 21 or later (glibc 2.34 or newer). To stay signed in between launches, a
desktop keyring (GNOME Keyring, KWallet, KeePassXC…); without one, Almatter asks for your
password at each start. Tested on Ubuntu and Debian 13 with GNOME; other desktops should work but are
not checked yet.

1. Download `Almatter-<version>-x86_64.AppImage` from the
   [Releases page](https://github.com/vincentnxi/almatter/releases).
2. Make it executable — in the file's *Properties* in the file manager (the wording varies by desktop), or
   `chmod +x Almatter-*.AppImage` — and open it.

Nothing else needs to be installed, and nothing is installed: the AppImage is the whole
program. It does not add itself to the applications menu. If it doesn't start on a
system without FUSE, run it with `--appimage-extract-and-run`.

**Updates install themselves**, as on Windows: the new AppImage is checked against the
author's signature, then replaces the file you started, under the same name, and starts
— the folder it sits in must be writable by you.

**Uninstalling** is deleting the AppImage. Your data lives in `~/.local/share/Almatter`
and `~/.local/share/almatter`; the saved sign-in is the keyring item "Almatter — session".

## Privacy and security

- There is **no telemetry, analytics or third-party service**. Almatter talks to the
  Mattermost server you sign in to, with two exceptions. The image of a link preview, and a
  picture whose address is written in a message, are downloaded from the website that
  hosts them, like a browser would — never from an address
  on your own computer or local network, whatever the page asks for. Turning link previews
  off in the settings stops that. And once a day Almatter reads the list of its own
  versions on GitHub, to tell you when a new one is out; nothing about you is sent, and
  the check can be turned off in the settings (General).
- An update is installed only if it carries an Ed25519 signature from the author's key,
  which never leaves the author's PC (it is not on GitHub). The key's public half is built
  into Almatter, which checks the downloaded installer (or AppImage) against it, and
  checks it again right before running it. A signature also names its version, so an
  older installer cannot be passed off as a newer one. Nothing is installed until you
  click *Restart to update*.
- Your password is never stored. On Windows, the session token is saved encrypted with
  Windows' data protection API (DPAPI), readable only by your Windows account. On Linux,
  it is kept in the desktop's keyring, which is encrypted with your login password; it is
  never written to a file.
- Messages are cached on your disk so they open instantly and remain readable offline.
- Found a security problem? Please report it privately — see [SECURITY.md](SECURITY.md).

## How it's built

```
core/                  Rust workspace
  almatter-core/       Mattermost API client, SQLite cache, WebSocket, offline outbox
  almatter-ffi/        C-compatible library (almatter_ffi.dll) exposing the core
app/Almatter.App/      Desktop app: Avalonia UI, MVVM, calls the core through P/Invoke
installer/             Inno Setup script, build and Windows Sandbox test scripts
packaging/linux/       Linux AppImage build scripts
design/                Interface mockups the UI was designed from
docs/                  Project notes (platform portability)
licenses/              Licences of bundled third-party assets
tools/                 Code generators (the standard emoji shortcode table)
```

All networking, caching and synchronisation happen in the Rust core, which contains no
`unsafe` code (`#![forbid(unsafe_code)]`) and no operating-system-specific code beyond
choosing its TLS library (the system's on Windows, rustls on Linux) and which update file
to fetch. The UI
exchanges JSON with it through a single FFI entry point. The C# side keeps OS-specific
code to a few isolated integration points.

The window is drawn by the processor, not the graphics card. That is unusual, and
deliberate: Avalonia's GPU path on Windows goes through ANGLE and Direct3D, which loads
the graphics driver into the process — measured on an NVIDIA machine, about 190 MB of
extra mapped code and 55 extra threads, for no measurable saving in the processor time
spent painting. On the same machine and the same conversation, drawing on the processor
uses 65 MB where the graphics card path uses 80 MB, and the window opens in 0.9 s rather
than 2.0 s. None of that is guaranteed elsewhere — a laptop with Intel graphics has a far
lighter driver — so it is a setting: add `"UseGpuRendering": true` to
`%LOCALAPPDATA%\Almatter\settings.json` and restart.

On a modest computer, **Performance mode** (settings, General) turns off the drop
shadows and the animations, which give the processor extra drawing work.

## Building from source

### Prerequisites

- [Rust](https://rustup.rs) (stable, MSVC toolchain — `rustup` offers to install the
  Visual Studio C++ build tools it needs)
- [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0)
- [Inno Setup 6](https://jrsoftware.org/isinfo.php) — only to build the installer

### Run a development build

```powershell
# 1. Build the Rust core (produces core\target\debug\almatter_ffi.dll)
cd core
cargo build -p almatter-ffi

# 2. Build and start the app (the csproj copies the DLL next to the executable)
cd ..
dotnet run --project app\Almatter.App
```

For a release build, use `cargo build --release -p almatter-ffi` and
`dotnet build -c Release`: each configuration picks up the matching Rust build.

> If Almatter is already running (including minimised to the notification area), Windows
> locks its files and the new build won't replace them. Quit it first. Since only one copy
> runs at a time, a development build started next to the installed Almatter would anyway
> just bring the installed one's window forward and exit.

### Run the tests

```powershell
cd core
cargo test
cd ..
dotnet test app\Almatter.App.Tests
```

The first command tests the Rust core; the second tests the app's logic that needs no
window (message parsing, the formatting toolbar, mentions, copy and paste with links,
settings).

### Update the emoji table

The standard emoji shortcodes (`:tada:`, `:smirk_cat:`) live in a generated file,
`app\Almatter.App\Models\EmojiShortcodesData.cs`, which is committed. Run this only
to pick up emoji added to Unicode since:

```powershell
node tools\generate-emoji-shortcodes.js
```

### Build the installer

```powershell
powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1
```

This builds the Rust core in release mode, publishes the app for `win-x64` with Native AOT
(it uses the same Visual Studio C++ build tools as Rust), and compiles
`installer\output\Almatter-Setup-<version>.exe`. The version comes from `<Version>` in
`app/Almatter.App/Almatter.App.csproj`.

`installer\test-in-sandbox.ps1` then installs that setup in a clean
[Windows Sandbox](https://learn.microsoft.com/windows/security/application-security/application-isolation/windows-sandbox/windows-sandbox-overview)
and checks that the app starts.

### Build the Linux AppImage

```sh
packaging/linux/build-in-container.sh
```

This needs podman or docker. It builds inside an `ubuntu:22.04` container, the oldest
system the AppImage supports, from a clean copy of the sources, and writes
`dist/Almatter-<version>-x86_64.AppImage`. `packaging/linux/build-appimage.sh` is the
build itself, for a machine that already has Rust, the .NET 11 SDK and `clang`.

<a id="other-platforms-en"></a>

## Other platforms

On Linux, a few things differ from Windows: the window keeps the system's own title bar,
and there is no icon in the notification area or badge on a taskbar icon. Almatter was
built to be portable: the Rust core and the Avalonia views run on macOS as they are too,
but there is no macOS package yet. What is specific to each system is listed in
[docs/PLATFORM_PORTABILITY.md](docs/PLATFORM_PORTABILITY.md) (in French), with a suggested
approach for macOS.

## Licence

Almatter is released under the [MIT License](LICENSE).

It bundles the Open Sans, Lato and IBM Plex Sans fonts under the SIL Open Font License 1.1, and
the Twemoji graphics (Copyright Twitter, Inc and other contributors) under CC-BY 4.0, turned
into a colour font. Its emoji shortcode table is generated from emoji-data (MIT) — see
[licenses/](licenses/).

Almatter is an independent project, not affiliated with or endorsed by Mattermost, Inc.
Mattermost is a trademark of Mattermost, Inc.

<br>

---

<a id="francais"></a>

# Almatter — en français

<p align="center">
  <a href="#english">English</a> · <b>Français</b>
</p>

Almatter est un client Mattermost personnel et indépendant. Il est né d'un constat :
l'application de bureau officielle repose sur Electron et occupe couramment 500 à 600 Mo
de mémoire. Almatter vise à assurer l'usage quotidien — lire, écrire, suivre les fils,
chercher, recevoir les notifications — pour une fraction de cette consommation, et à
rester utilisable sur des machines anciennes.

> **État : préversion (0.31.3).** Utilisé au quotidien, mais tout n'est pas encore poli.
> Fonctionne sous **Windows** et, depuis la 0.29.0, sous **Linux** (AppImage).
> L'interface est disponible **en français et en anglais**, au choix dans les réglages.

## Fonctionnalités

- **Changement de canal instantané** — les messages sont gardés en cache sur le disque
  (SQLite) : un canal s'ouvre tout de suite depuis le cache, puis se met à jour auprès
  du serveur. En remontant la conversation, les messages plus anciens se chargent,
  jusqu'au début du canal.
- **Mises à jour en temps réel** par WebSocket : nouveaux messages, modifications,
  réactions, indicateur de saisie, présence, et état de lecture synchronisé avec vos
  autres appareils.
- **Messagerie** — rendu Markdown avec barre de mise en forme, modification et
  suppression, fils de discussion dans un panneau latéral (ouverts par le bouton de réponse ou, en option, d'un clic sur le message), réactions et sélecteur
  d'émojis, `@mentions` avec autocomplétion, messages épinglés, liste des membres
  d'un canal, son en-tête et ses signets, et un panneau des fichiers qui y ont été
  partagés.
- **Pièces jointes** — joindre des fichiers, les glisser sur la fenêtre, ou coller
  directement images et fichiers dans la zone de saisie, avec une barre de progression pendant leur envoi. Un texte collé depuis une page web garde ses liens, de même qu'un texte copié depuis un message. Une sélection traverse tous les paragraphes, listes et blocs de code d'un message, mot par mot après un double-clic.
- **Images** — les images d'un message peuvent être repliées, les GIF s'animent d'un clic
  (un seul à la fois), et une image dont l'adresse figure dans le texte (un GIF Giphy,
  par exemple) s'affiche en dessous.
- **Aperçus de liens**, repliables un par un et désactivables dans les réglages.
- **Pseudos en couleur** — le nom de chaque personne prend une teinte de son avatar,
  lisible dans tous les thèmes ; un réglage les remet tous dans la couleur du texte.
- **Recherche** dans les messages, conversation retrouvée par son nom depuis la barre
  latérale (Ctrl+K), parcours et ajout de canaux, messages directs.
- **Favoris** — glisser un canal ou une conversation dans les Favoris, à la place
  choisie, ou passer par son menu du clic droit. Les favoris sont partagés avec vos
  autres applications Mattermost ; leur ordre est propre à chaque appareil.
- **File d'envoi hors ligne** — les messages écrits sans connexion sont mis en attente
  et envoyés au retour de celle-ci.
- **Plusieurs serveurs** — un autre serveur s'ajoute depuis le menu du nom d'équipe, en
  haut de la barre latérale. Tous restent connectés : leurs notifications, leurs sons et
  leur pastille de non-lus arrivent pendant qu'un autre est affiché, et chacun garde son
  propre cache.
- **Intégration à Windows** — notifications depuis la zone de notification (un message,
  ou une réaction que quelqu'un a mise sur l'un des vôtres) — celles qui vous sont
  destinées (mentions, messages privés, réponses dans vos fils, liens vers vos messages,
  réactions) marquées 🔔, avec une pastille verte @ ou bulle sur la photo de l'auteur, et seules à faire du bruit (le son du système ou l'un des six d'Almatter), sauf si vous demandez un son pour tous les messages, et aucune quand votre statut est « Ne pas déranger » —, pastille de non-lus sur l'icône de
  la barre des tâches, barre de titre assortie au thème.
- **Intégration à Linux** — les mêmes notifications (marques, pastille, son, clic qui
  ouvre le message) par le service de notifications du bureau, la session gardée dans le
  trousseau du bureau, les émojis en couleur.
- **Apparence** — thèmes clair et sombre (ou celui de Windows), six couleurs
  d'accentuation, mode contraste réduit, onze thèmes de couleurs (Aube et Crépuscule en
  dégradé, Salon en gris ardoise, clair ou sombre, Nord, Escale en bleu marine et mandarine, Cardamome, Automne en gris chauds de brume avec un accent rouille, or ou mousse, Papier en gris chauds de papier et de pierre, Graphite, clair à colonne sombre ou sombre, Sapin en vert sapin et cuivre, clair à colonne vert sapin ou sombre, Cadran, gris clair ou sombre à colonne anthracite et commandes en relief), taille du texte des
  messages réglable au demi-point, choix entre Open Sans (la police du client officiel),
  Lato, IBM Plex Sans et la police système, entre les émojis du système et Twemoji. Une ligne
  « nouveau » marque le début des messages non lus, et les messages qui vous mentionnent
  ressortent. Les réglages s'ouvrent dans une fenêtre à part, où vous pouvez aussi
  changer vos prénom, nom et surnom.

### Pas encore pris en charge

- La connexion avec **double authentification ou SSO** (GitLab, SAML, Office 365…).
  Seuls l'identifiant (ou l'e-mail) et le mot de passe fonctionnent aujourd'hui.
- Plusieurs équipes sur un même serveur, les appels, Boards, Playbooks et les plugins.
- macOS — voir [Autres plateformes](#autres-plateformes).

## Installation

### Windows

**Configuration requise :** Windows 10 ou 11, 64 bits (x64).

1. Téléchargez `Almatter-Setup-<version>.exe` depuis la
   [page des versions](https://github.com/vincentnxi/almatter/releases).
2. Lancez-le. Almatter s'installe pour votre seul compte utilisateur, sans droits
   d'administrateur.

Rien d'autre à installer : Almatter est compilé à l'avance en code natif et apporte avec
lui tout ce dont il a besoin.

> L'installeur n'est pas encore signé : Windows SmartScreen peut signaler un éditeur
> inconnu. Cliquez sur *Informations complémentaires → Exécuter quand même*.

**Les mises à jour s'installent d'elles-mêmes.** Quand une nouvelle version sort, Almatter
la télécharge en arrière-plan, vérifie qu'elle est bien signée par son auteur, et le
bandeau au-dessus de la conversation propose *Redémarrer pour mettre à jour* : un clic,
et Almatter se ferme, se met à jour et revient tout seul, sans l'avertissement de
SmartScreen. Les versions sorties avant cette fonction renvoient seulement vers la page
des versions : installez une fois la nouvelle à la main, comme ci-dessus.

Lancer un nouvel installeur par-dessus l'installation existante fonctionne toujours.

**Désinstaller** depuis les Paramètres de Windows supprime le programme et propose de
supprimer aussi vos données (connexion enregistrée, réglages, messages en cache). Ces
données se trouvent dans `%LOCALAPPDATA%\Almatter`.

### Linux

**Configuration requise :** une distribution 64 bits (x86-64) à partir d'Ubuntu 22.04,
Debian 12, Fedora 35 ou Linux Mint 21 (glibc 2.34 ou plus récente). Pour rester connecté
d'un lancement à l'autre, un trousseau de bureau (GNOME Keyring, KWallet, KeePassXC…) ;
sans lui, Almatter demande votre mot de passe à chaque démarrage. Testé sur Ubuntu et Debian 13 avec
GNOME ; les autres bureaux devraient fonctionner mais ne sont pas encore vérifiés.

1. Téléchargez `Almatter-<version>-x86_64.AppImage` depuis la
   [page des versions](https://github.com/vincentnxi/almatter/releases).
2. Rendez-le exécutable — dans les *Propriétés* du fichier, dans le gestionnaire de
   fichiers (l'intitulé varie selon le bureau), ou `chmod +x Almatter-*.AppImage` — puis ouvrez-le.

Rien d'autre à installer, et rien ne s'installe : l'AppImage est le programme entier.
Elle ne s'ajoute pas au menu des applications. Si elle ne démarre pas sur un système sans
FUSE, lancez-la avec `--appimage-extract-and-run`.

**Les mises à jour s'installent d'elles-mêmes**, comme sous Windows : la nouvelle AppImage
est vérifiée avec la signature de l'auteur, puis remplace le fichier que vous avez lancé,
sous le même nom, et démarre — le dossier où il se trouve doit vous être accessible en
écriture.

**Désinstaller**, c'est supprimer l'AppImage. Vos données se trouvent dans
`~/.local/share/Almatter` et `~/.local/share/almatter` ; la connexion enregistrée est
l'élément « Almatter — session » du trousseau.

## Confidentialité et sécurité

- **Aucune télémétrie, aucune mesure d'audience, aucun service tiers.** Almatter
  communique avec le serveur Mattermost auquel vous vous connectez, à deux exceptions
  près. L'image d'un aperçu de lien, et une image dont l'adresse est écrite dans un
  message, sont téléchargées depuis le site qui les héberge,
  comme le ferait un navigateur — jamais depuis une adresse de votre ordinateur ou de
  votre réseau local, quoi que la page demande. Désactiver les aperçus de liens dans les
  réglages supprime ces téléchargements. Et une fois par jour, Almatter consulte la liste
  de ses propres versions sur GitHub pour vous prévenir quand une nouvelle sort ; rien
  sur vous n'est envoyé, et la vérification se désactive dans les réglages (Général).
- Une mise à jour n'est installée que si elle porte une signature Ed25519 faite avec la
  clé de l'auteur, qui ne quitte jamais son PC (elle n'est pas sur GitHub). La partie
  publique de cette clé est intégrée à Almatter, qui vérifie l'installeur (ou l'AppImage)
  téléchargé puis le vérifie de nouveau juste avant de le lancer. La signature nomme
  aussi la version, si bien qu'un installeur plus ancien ne peut pas se faire passer pour
  un plus récent. Rien ne s'installe avant votre clic sur *Redémarrer pour mettre à jour*.
- Votre mot de passe n'est jamais enregistré. Sous Windows, le jeton de session est
  chiffré avec la protection de données de Windows (DPAPI) et lisible uniquement par
  votre compte Windows. Sous Linux, il est gardé dans le trousseau du bureau, chiffré avec
  votre mot de passe de session ; il n'est jamais écrit dans un fichier.
- Les messages sont mis en cache sur le disque pour s'ouvrir instantanément et rester
  lisibles hors ligne.
- Vous avez trouvé un problème de sécurité ? Merci de le signaler en privé — voir
  [SECURITY.md](SECURITY.md).

## Organisation du code

```
core/                  Espace de travail Rust
  almatter-core/       Client de l'API Mattermost, cache SQLite, WebSocket, file hors ligne
  almatter-ffi/        Bibliothèque compatible C (almatter_ffi.dll) qui expose le cœur
app/Almatter.App/      Application de bureau : interface Avalonia, MVVM, appelle le cœur par P/Invoke
installer/             Script Inno Setup, scripts de fabrication et de test en Windows Sandbox
packaging/linux/       Scripts de fabrication de l'AppImage Linux
design/                Maquettes à partir desquelles l'interface a été conçue
docs/                  Notes du projet (portabilité)
licenses/              Licences des ressources tierces embarquées
tools/                 Générateurs de code (table des raccourcis emoji standards)
```

Le réseau, le cache et la synchronisation sont entièrement pris en charge par le cœur
Rust, qui ne contient ni code `unsafe` (`#![forbid(unsafe_code)]`) ni code propre à un
système d'exploitation, hormis le choix de sa bibliothèque TLS (celle du système sous
Windows, rustls sous Linux) et du fichier de mise à jour à télécharger. L'interface échange du JSON avec lui par un point d'entrée FFI
unique. Côté C#, le code propre à Windows est cantonné à quelques points d'intégration
isolés.

La fenêtre est dessinée par le processeur, pas par la carte graphique. C'est inhabituel,
et délibéré : sous Windows, le chemin GPU d'Avalonia passe par ANGLE puis Direct3D, ce
qui charge le pilote graphique dans le processus — mesuré sur une machine NVIDIA, environ
190 Mo de code mappé et 55 threads de plus, sans aucun gain mesurable sur le temps
processeur passé à peindre. Sur la même machine et la même conversation, le rendu par le
processeur occupe 65 Mo là où le chemin graphique en occupe 80, et la fenêtre s'ouvre en
0,9 s au lieu de 2,0 s. Rien de tout cela n'est garanti ailleurs — un portable à carte
Intel a un pilote bien plus léger — d'où un réglage : ajouter `"UseGpuRendering": true`
dans `%LOCALAPPDATA%\Almatter\settings.json`, puis relancer.

Sur un ordinateur modeste, le **Mode performances** (réglages, Général) supprime les
ombres portées et les animations, qui donnent du travail de dessin en plus au processeur.

## Compiler depuis les sources

### Prérequis

- [Rust](https://rustup.rs) (stable, chaîne MSVC — `rustup` propose d'installer les
  outils de compilation C++ de Visual Studio nécessaires)
- [SDK .NET 11](https://dotnet.microsoft.com/download/dotnet/11.0)
- [Inno Setup 6](https://jrsoftware.org/isinfo.php) — uniquement pour fabriquer
  l'installeur

### Lancer une version de développement

```powershell
# 1. Compiler le cœur Rust (produit core\target\debug\almatter_ffi.dll)
cd core
cargo build -p almatter-ffi

# 2. Compiler et lancer l'application (le csproj copie la DLL à côté de l'exécutable)
cd ..
dotnet run --project app\Almatter.App
```

Pour une version Release, utilisez `cargo build --release -p almatter-ffi` et
`dotnet build -c Release` : chaque configuration reprend la compilation Rust
correspondante.

> Si Almatter est déjà ouvert (y compris réduit dans la zone de notification), Windows
> verrouille ses fichiers et la nouvelle compilation ne les remplace pas. Quittez-le
> d'abord. Comme un seul exemplaire tourne à la fois, une version de développement lancée
> à côté d'Almatter installé se contenterait de toute façon de ramener la fenêtre de
> celui-ci au premier plan, puis de se fermer.

### Lancer les tests

```powershell
cd core
cargo test
cd ..
dotnet test app\Almatter.App.Tests
```

La première commande teste le cœur Rust ; la seconde teste la logique de l'application
qui n'a pas besoin de fenêtre (lecture des messages, barre de mise en forme, mentions,
copier-coller avec liens, réglages).

### Mettre à jour la table des emojis

Les raccourcis des emojis standards (`:tada:`, `:smirk_cat:`) sont dans un fichier
généré, `app\Almatter.App\Models\EmojiShortcodesData.cs`, qui est versionné. Ce script
ne sert qu'à récupérer les emojis ajoutés à Unicode depuis :

```powershell
node tools\generate-emoji-shortcodes.js
```

### Fabriquer l'installeur

```powershell
powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1
```

Le script compile le cœur Rust en mode release, publie l'application pour `win-x64` en
Native AOT (avec les mêmes outils de compilation C++ de Visual Studio que Rust) et
produit `installer\output\Almatter-Setup-<version>.exe`. Le numéro de version provient de
`<Version>` dans `app/Almatter.App/Almatter.App.csproj`.

`installer\test-in-sandbox.ps1` installe ensuite ce fichier dans une
[Windows Sandbox](https://learn.microsoft.com/fr-fr/windows/security/application-security/application-isolation/windows-sandbox/windows-sandbox-overview)
vierge et vérifie que l'application démarre.

### Fabriquer l'AppImage Linux

```sh
packaging/linux/build-in-container.sh
```

Il faut podman ou docker. La fabrication se fait dans un conteneur `ubuntu:22.04`, le
système le plus ancien pris en charge, à partir d'une copie propre des sources, et produit
`dist/Almatter-<version>-x86_64.AppImage`. `packaging/linux/build-appimage.sh` est la
fabrication elle-même, pour une machine qui a déjà Rust, le SDK .NET 11 et `clang`.

<a id="autres-plateformes"></a>

## Autres plateformes

Sous Linux, quelques points diffèrent de Windows : la fenêtre garde la barre de titre du
système, et il n'y a ni icône dans la zone de notification ni pastille sur une icône de
barre des tâches. Almatter a été conçu pour être portable : le cœur Rust et les vues
Avalonia fonctionnent aussi tels quels sous macOS, mais il n'existe pas encore de paquet
macOS. Ce qui est propre à chaque système est recensé dans
[docs/PLATFORM_PORTABILITY.md](docs/PLATFORM_PORTABILITY.md), avec une piste pour macOS.

## Licence

Almatter est distribué sous [licence MIT](LICENSE).

Il embarque les polices Open Sans, Lato et IBM Plex Sans, sous SIL Open Font License 1.1, et
les images Twemoji (Copyright Twitter, Inc et autres contributeurs), sous CC-BY 4.0,
converties en police couleur. Sa table de raccourcis emoji est générée à partir
d'emoji-data (MIT) — voir [licenses/](licenses/).

Almatter est un projet indépendant, sans lien avec Mattermost, Inc. ni approuvé par
elle. Mattermost est une marque de Mattermost, Inc.
