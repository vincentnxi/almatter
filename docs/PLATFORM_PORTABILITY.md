# Portage macOS / Linux — état des lieux

Notes pour la reprise du projet sur une autre plateforme. Le choix Rust + Avalonia
(voir la mémoire du projet, décision du 2026-09-03) visait justement cette portabilité ;
ce document liste précisément ce qui est déjà acquis et ce qui, dans le travail réalisé
depuis, est spécifique à Windows et à réécrire.

## Déjà portable

- **`core/almatter-core` + `core/almatter-ffi`** : Rust pur (reqwest, rusqlite, tokio,
  tokio-tungstenite, serde). Aucun code spécifique à un OS. `#![forbid(unsafe_code)]`
  sur `almatter-core` ; tout ce qui touche la frontière FFI est confiné à `almatter-ffi`.
  Devrait se recompiler tel quel pour macOS/Linux (à vérifier : la feature `native-tls`
  de `tokio-tungstenite` s'appuie sur la brique TLS de l'OS — Secure Transport sur macOS,
  OpenSSL sur Linux — donc juste une dépendance système à avoir en place au build, pas
  de code à changer).
- **`app/Almatter.App/Views/*.axaml` + ViewModels + Models** : XAML Avalonia, liaisons de
  données, commandes — rendu par le moteur cross-platform d'Avalonia (Skia), aucune
  dépendance Windows dans ces fichiers eux-mêmes.
- **`NativeCore.cs`** : le nom de bibliothèque P/Invoke est `"almatter_ffi"` **sans
  extension** (`app/Almatter.App/Interop/NativeCore.cs:21`) — .NET résout automatiquement
  `almatter_ffi.dll` / `libalmatter_ffi.so` / `libalmatter_ffi.dylib` selon l'OS. Le
  csproj copie celui des trois que Cargo produit sur la machine de build (propriété
  `CoreLibrary`, choisie d'après le système qui compile).
- **Le projet lui-même** cible une version de .NET sans suffixe de système depuis le
  2026-10-09 (`net10.0` au lieu de `net10.0-windows`, puis `net11.0` depuis le
  2026-12-08) : il se compile donc sous Linux et macOS, et le compilateur signale
  tout appel à une API .NET réservée à Windows qui ne serait pas derrière un
  `OperatingSystem.IsWindows()`. Attention, il ne voit pas les `DllImport` vers
  `user32.dll` et consorts : ceux-là restent à garder à la main.
- **La compilation sous Linux est vérifiée à chaque envoi** par
  `.github/workflows/build-linux.yml` (cœur Rust, ses tests, puis l'application, sur
  Ubuntu). Ce fichier fait aussi office de liste des prérequis : un compilateur C,
  `pkg-config`, `libssl-dev`, Rust et le SDK .NET 11. Il prouve que le code compile, pas
  que l'application fonctionne.
- **Premier lancement sous Linux le 2026-10-17** (Ubuntu, session graphique avec Wayland
  et XWayland) : compilation sans avertissement, `libalmatter_ffi.so` chargée, connexion
  au serveur et affichage normaux. C'est un constat d'usage, pas une recette de test :
  les points marqués « à tester » plus bas n'ont pas été vérifiés un par un.

  Pour compiler et lancer à la main (prérequis : voir ci-dessus ; Rust vient de
  `rustup`). Le SDK .NET 11 ne vient pas des dépôts Ubuntu : Ubuntu 26.04 n'y propose que
  `dotnet-sdk-10.0` (vérifié le 2026-12-08). Il s'installe avec le script de Microsoft,
  `dotnet-install.sh --channel 11.0`. L'application publiée n'en a pas besoin, elle est
  compilée en code natif.

  ```bash
  cd core && cargo build -p almatter-ffi                 # d'abord : dotnet build ne lance jamais cargo
  cd ../app/Almatter.App && dotnet build
  dotnet bin/Debug/net11.0/Almatter.dll
  ```

  Le csproj copie `libalmatter_ffi.so` à côté de `Almatter.dll`. Sous Linux, la session
  est mémorisée dans le trousseau du bureau (voir le tableau) ; sans trousseau, le mot de
  passe est redemandé à chaque lancement.

  Lancé à distance (SSH), il faut passer par `systemd-run --user` pour que l'application
  hérite de l'environnement de la session graphique : sans `XDG_DATA_DIRS`, `xdg-open` ne
  voit pas les applications installées en snap (Firefox sous Ubuntu) et ouvre les liens
  dans l'éditeur de texte.

## Spécifique à Windows (ajouté depuis le début du projet)

**Windows Forms n'est plus utilisé depuis le 2026-09-14** (`UseWindowsForms` retiré) : il
coûtait ~13 Mo pour une icône de notification et le presse-papiers, et n'existe pas hors
Windows. Ce qui reste propre à Windows est isolé ci-dessous ; chaque ligne est derrière
un `OperatingSystem.IsWindows()` et ne fait simplement rien ailleurs, sauf mention
contraire.

| Fonctionnalité | Fichier | Mécanisme Windows | Piste macOS / Linux |
|---|---|---|---|
| Notifications de mention (+ icône de la zone de notification) | `Services/DesktopNotifier.cs` (`WindowsTrayNotifier`), utilisé via l'interface `IDesktopNotifier` | `Shell_NotifyIconW` (shell32, P/Invoke sans `unsafe`) ; le clic revient comme message fenêtre, reçu par `Win32Properties.AddWndProcHookCallback` d'Avalonia ; l'avatar de l'auteur devient une icône via `CreateIconFromResourceEx` (user32), à partir du PNG rond que dessine `Services/RoundAvatar.cs` (Skia, portable : la photo ou, à défaut, les initiales, plus la pastille verte « @ » ou bulle d'une mention ou d'un message privé) | Linux : fait (2026-12-11), `Services/LinuxDesktopNotifier.cs` — `org.freedesktop.Notifications` sur le bus de session (Tmds.DBus.Protocol, comme le trousseau), une connexion ouverte à la première notification et rouverte après une erreur. Même image qu'à Windows, envoyée en pixels RGBA dans l'indice `image-data` (aucun fichier écrit) ; 🔔 devant le titre d'une notification personnelle ; `sound-name` `message-new-instant` ou `suppress-sound` ; corps échappé quand le service annonce `body-markup`. Le clic revient par le signal `ActionInvoked` (action `default`) ; les notifications restant dans la liste du bureau, chacune est retenue par son identifiant (200 au plus) et `Clicked` transmet celle qui a été cliquée. Vérifié sous GNOME (Ubuntu 26.10, Wayland) : affichage, image, clic qui ramène la fenêtre sur le message. Restent KDE et Xfce. Pas d'icône permanente sous Linux, par choix (décidé le 2026-12-11 : GNOME n'en montre pas sans extension). macOS : `UNUserNotificationCenter` ; ailleurs `DesktopNotifier.Create` renvoie une implémentation vide (l'app marche, sans notifications). |
| Barre de titre sombre | `Views/MainWindow.axaml.cs` (`ApplyTitleBarTheme`, P/Invoke `dwmapi.dll`) | `DwmSetWindowAttribute` (Windows uniquement) | macOS : `NSWindow.appearance` (interop Cocoa/Avalonia natif). Linux : dépend du gestionnaire de fenêtres, généralement non pilotable depuis l'appli — probablement à laisser tomber ou no-op. |
| Pas de barre de titre (fenêtre principale, tous les thèmes) | `Views/ThemeResources.cs` (`headerTitle`, `HeaderTitleBarHeight`), en-têtes du canal et du fil, nom de l'équipe, `AppGrid` et styles des boutons de fenêtre dans `MainWindow.axaml` | `ExtendClientAreaToDecorationsHint` d'Avalonia : la fenêtre s'étend sous la barre de titre et Avalonia dessine lui-même les boutons réduire/agrandir/fermer. La hauteur de barre vaut celle de l'en-tête du canal (52), les trois boutons y sont centrés, et le nom de la fenêtre est masqué (opacité de `PART_TitleTextPanel`, panneau du gabarit Fluent `WindowDrawnDecorations`). `AppGrid` porte le rôle `User` pour que tout reste cliquable sous cette bande ; seuls l'en-tête du canal, celui du fil et le nom de l'équipe portent `WindowDecorationProperties.ElementRole="TitleBar"` (ils déplacent la fenêtre), leurs boutons repassant en `User`. Une colonne vide (`CaptionReserveWidth`) garde la place des boutons de la fenêtre. Réservé à Windows par un `OperatingSystem.IsWindows()` ; ailleurs, la barre du système reste | Linux : selon le compositeur (Wayland surtout), l'extension marche mal ou pas du tout — garder la barre du système. macOS : Avalonia sait étendre sous la barre en gardant les feux tricolores natifs, mais ils sont à gauche : il faudrait réserver la place dans le nom de l'équipe plutôt qu'à droite de l'en-tête. |
| Badge sur l'icône (barre des tâches) | `Services/TaskbarBadge.cs` (COM `ITaskbarList3` obtenu par `CoCreateInstance`, méthodes appelées par leur position dans la vtable via des délégués — pas de `[ComImport]`, absent en Native AOT, ni d'`unsafe` ; `CreateIconIndirect`) | Shell Windows uniquement. Le **dessin** de la pastille (`RenderPixels`) passe par Skia et est portable ; seule sa pose sur le bouton est propre à Windows | macOS : `NSDockTile.badgeLabel` (interop Cocoa). Linux : pas d'équivalent standard (quelques DE supportent l'API Unity Launcher, la plupart non) — no-op probable. |
| Un seul exemplaire à la fois : relancer Almatter ramène la fenêtre déjà ouverte | `Services/SingleInstance.cs`, appelé par `Program.Main` et `App.OnFrameworkInitializationCompleted` | Le verrou (`Mutex` nommé `Local\Almatter-…`) et le canal (`NamedPipeServerStream`/`ClientStream` avec `PipeOptions.CurrentUserOnly`) sont des API .NET multiplateformes ; le nom est un condensé de l'utilisateur et de la session. Propre à Windows : `AllowSetForegroundWindow` + `GetNamedPipeServerProcessId` (le second exemplaire cède au premier le droit de passer au premier plan, sinon sa fenêtre ne ferait que clignoter) et `ShowWindow(SW_RESTORE)` (rend à une fenêtre réduite son état d'avant, agrandie comprise) — P/Invoke sans `unsafe` | **Non testé** sous Linux/macOS. .NET y fait du mutex nommé un fichier verrouillé et du canal un socket Unix sous `/tmp` (d'où le nom condensé, qui ne révèle pas l'utilisateur). Sans `AllowSetForegroundWindow`, le gestionnaire de fenêtres peut refuser le premier plan et seulement signaler la fenêtre ; `RestoreWindow` renvoie `false` et l'app se rabat sur `WindowState = Normal`. |
| Présence « disponible » tenue à jour (inactivité du poste) | `Services/SystemIdle.cs`, utilisé par `ReportActivityAsync` dans `MainViewModel` | `GetLastInputInfo` (user32, P/Invoke sans `unsafe`) : temps écoulé depuis la dernière saisie clavier/souris sur tout le poste. Tant qu'il est sous 5 min, l'app signale chaque minute au serveur que l'utilisateur est actif (sinon le serveur le passe « absent ») | Hors Windows, `IdleTime()` renvoie `null` et l'app se considère toujours active : on reste « disponible » tant qu'elle tourne. Linux : `org.freedesktop.ScreenSaver.GetSessionIdleTime` (D-Bus) ou XScreenSaver sous X11 ; macOS : `CGEventSourceSecondsSinceLastEventType`. |
| Choix du moteur de rendu (processeur par défaut) | `Program.cs` (`RenderingMode`), réglage `AppSettings.UseGpuRendering` | `Win32PlatformOptions { RenderingMode = [Win32RenderingMode.Software] }`. Sur Windows le chemin GPU d'Avalonia passe par ANGLE → Direct3D, ce qui charge le pilote graphique dans le processus : mesuré ici, deux bibliothèques NVIDIA (~190 Mo de code mappé) et 55 threads de plus, pour un gain nul en CPU de rendu. Voir le commentaire de `UseGpuRendering` pour les chiffres | Le raisonnement est le même ailleurs mais **non mesuré** : l'équivalent est `X11PlatformOptions { RenderingMode = [X11RenderingMode.Software] }` (Linux) et `AvaloniaNativePlatformOptions` (macOS). À mesurer avant de reprendre le même défaut — un pilote Mesa/Intel est bien plus léger qu'un pilote NVIDIA, et le réglage existe déjà pour basculer. |
| Session persistée de façon sécurisée | `Services/SessionStore.cs` | `System.Security.Cryptography.ProtectedData` (DPAPI, Windows uniquement) — paquet NuGet explicite depuis le retrait de Windows Forms, qui l'apportait implicitement. **Linux (depuis le 2026-12-11)** : trousseau du bureau via l'API Secret Service (GNOME Keyring, KWallet, KeePassXC…), en D-Bus avec `Tmds.DBus.Protocol` qu'Avalonia embarque déjà (`Services/LinuxSecretStore.cs`). Le jeton est rangé sous « Almatter — session » ; si le trousseau est verrouillé (connexion automatique), son propre dialogue demande le mot de passe, et l'enregistrement se fait en arrière-plan pour ne pas bloquer la fenêtre. **Pas de repli sur un fichier** : sans trousseau, la session n'est pas mémorisée, plutôt que de poser le jeton sur le disque. Vérifié sous Ubuntu 26.10 (GNOME Keyring). macOS : `Save` n'écrit rien et `Load` ne renvoie rien, le mot de passe est redemandé à chaque lancement | macOS : Keychain (interop Security.framework). Linux : fait ; à vérifier sous KDE (KWallet) et Xfce. |
| Pièce jointe qui est un programme : montrée dans le gestionnaire de fichiers au lieu d'être lancée | `ViewModels/MainViewModel.cs` (`OpenDownloadedFile`, liste `ProgramFileExtensions`) | `explorer.exe /select,"chemin"` (Windows uniquement). Les autres pièces jointes s'ouvrent comme avant, avec le programme associé (`UseShellExecute`). Même marqué « provenant d'Internet » (ligne suivante), un script pour un interpréteur installé, un bloc-notes OneNote ou une aide `.chm` s'exécuteraient sans question : la liste couvre aussi ces formats-là | Hors Windows, l'app ouvre déjà le dossier contenant le fichier (gestionnaire par défaut). macOS : `open -R chemin` révèle le fichier dans le Finder. Linux : `org.freedesktop.FileManager1.ShowItems` (D-Bus) sait sélectionner le fichier ; à défaut, ouvrir le dossier suffit. La liste d'extensions inclut déjà `.sh`, `.command`, `.desktop`, `.app`, `.appimage`. |
| Pièces jointes marquées « provenant d'Internet » | `Services/MarkOfTheWeb.cs`, appelé par `OpenAttachmentAsync` et `SaveAttachmentAsync` dans `MainViewModel` | Flux NTFS `Zone.Identifier` (`ZoneId=3`) écrit à côté du fichier, comme le fait un navigateur : SmartScreen demande avant de lancer un programme, Office ouvre en mode protégé avec les macros bloquées, et ce qui sort d'une archive marquée l'est aussi. La copie enregistrée par l'utilisateur reçoit sa propre marque | macOS : attribut étendu `com.apple.quarantine` (`xattr`), que Gatekeeper lit avant d'ouvrir un programme. Linux : pas d'équivalent système ; certains gestionnaires lisent l'attribut `user.xdg.origin.url`, sans effet de protection — no-op acceptable, la liste d'extensions reste la vraie défense. |
| Son des notifications (Réglages › Son : « Par défaut » ou un des sons d'Almatter, bouton Écouter) | `Services/NotificationSounds.cs`, `WindowsTrayNotifier.Show` | « Par défaut » : le son que joue Windows avec la notification, comme avant. Un son d'Almatter (WAV intégré à l'exécutable, `Assets/Sounds`, fabriqués par `tools/generate-notification-sounds.cs`) : la notification part avec `NIIF_NOSOUND` et l'app joue le son elle-même avec `PlaySoundW` (winmm, P/Invoke sans `unsafe`, `SND_MEMORY` depuis une copie en mémoire native jamais libérée, `SND_SYSTEM` pour suivre le volume « Sons système »). Comme ce son ne passe plus par Windows, l'app vérifie elle-même avant de le jouer : `SHQueryUserNotificationState` (plein écran, heures calmes) et le registre (`ToastEnabled`, `NOC_GLOBAL_SETTING_ALLOW_NOTIFICATION_SOUND`, `Enabled` de l'AppUserModelID). Le bouton Écouter joue `Notification.Default` pour « Par défaut » | Linux : fait (2026-12-14, non vérifié sur une VM) — le son est écrit une fois dans le dossier privé (`~/.local/share/Almatter/sounds`) et la notification le passe dans l'indice `sound-file` (sinon `sound-name` `message-new-instant`) : c'est le bureau qui le joue, avec son propre « Ne pas déranger ». Bouton Écouter : `pw-play`, `paplay` puis `aplay` (arguments en liste, jamais de shell) ; « Par défaut » : `canberra-gtk-play -i message-new-instant`. macOS : `UNNotificationSound` avec un fichier du bundle. |
| Teinte du logo (Apparence › Icône de l'application) sur les raccourcis et dans la zone de notification | `Services/AppIcon.cs` (`SyncShortcutIcon`), `installer/Almatter.iss` (`IconFilename`), `WindowsTrayNotifier.SetIcon` | L'icône intégrée à l'exécutable ne change plus une fois installé : l'installeur fait donc pointer les raccourcis vers `almatter-icon.ico`, à côté de l'exécutable, que l'app réécrit dans la teinte choisie (fichier temporaire puis remplacement) avant d'appeler `SHChangeNotify(SHCNE_ASSOCCHANGED)` (shell32, P/Invoke sans `unsafe`) pour qu'Explorer redessine. L'icône de la zone de notification est lue dans ce même fichier (`ExtractIconW`). Un raccourci épinglé à la barre des tâches avant la 0.21 garde l'icône de l'exécutable jusqu'à ce qu'il soit épinglé de nouveau. Les fenêtres, elles, prennent la teinte partout via `Window.Icon` (portable) | Hors Windows, `SyncShortcutIcon` ne fait rien : seule l'icône des fenêtres suit. Linux : l'icône d'un lanceur vient du fichier `.desktop` (`Icon=`), que l'app pourrait réécrire de la même façon. macOS : `NSApplication.applicationIconImage` pour le Dock pendant que l'app tourne ; l'icône du bundle dans le Finder ne se change pas proprement. |
| Teinte du logo dans l'en-tête des notifications (écran, centre de notifications, écran verrouillé) | `Services/NotificationIdentity.cs` (`Claim` dans `Program.Main`, `Sync` dans `MainWindow`), `installer/Almatter.iss` (`AppUserModelID` des raccourcis, clé `[Registry]`) | Sans identité propre, Windows dessine cet en-tête avec l'icône intégrée à l'exécutable, donc toujours bleue. Le processus prend un AppUserModelID explicite (`SetCurrentProcessExplicitAppUserModelID`, shell32, P/Invoke sans `unsafe`) et l'app l'enregistre sous `HKCU\Software\Classes\AppUserModelId\Almatter.Desktop` avec `DisplayName` et `IconUri` → `%LOCALAPPDATA%\Almatter\notification-icon.png`, l'image PNG 256 px tirée du `.ico` de la teinte (`IconPng.Largest`). Windows relit ce PNG à chaque notification. L'identifiant décidant aussi du regroupement dans la barre des tâches, les raccourcis de l'installeur portent le même ; un raccourci épinglé avant doit être épinglé de nouveau. Les builds Debug utilisent `Almatter.Desktop.Debug` | Rien à faire tel quel. Linux : fait — pas d'enregistrement ; `Sync` écrit le même PNG dans `~/.local/share/Almatter` (dossier réservé à l'utilisateur) et chaque notification le passe en `app_icon`, avec `DisplayName` en `app_name`. macOS : l'icône vient du bundle, non modifiable proprement. |
| Contournement d'une fuite d'Avalonia : un objet USER perdu à chaque retour du focus dans une zone de texte | `Services/ImeContextLeakGuard.cs`, installé par `App.OnFrameworkInitializationCompleted` | Le module de saisie Windows d'Avalonia (`Imm32InputMethod`) détache le contexte IME de la fenêtre quand le focus quitte une zone de texte, en crée un neuf (`ImmCreateContext`) au retour et ne le détruit jamais. Juste avant qu'une `TextBox` prenne le focus, si la fenêtre n'a aucun contexte, l'app lui rend le sien (`ImmAssociateContextEx` avec `IACE_DEFAULT`, imm32, P/Invoke sans `unsafe`) : Avalonia le réutilise au lieu d'en créer un. Mesuré le 2026-12-08 : 50 allers-retours du focus coûtaient 48 objets USER, plus aucun après | Rien à faire : la fuite tient au code Windows d'Avalonia ; hors Windows, `Install` ne fait rien. À retirer quand Avalonia détruira lui-même ses contextes. |
| Déménagement du cache hors du profil itinérant quand Roaming est sur un autre disque | `core/almatter-core/src/db.rs` (`copy_data_dir`, `open_unshared`) | Un renommage ne traverse pas les disques ; le dossier est alors copié. Pendant la copie, la base est ouverte avec `share_mode(FILE_SHARE_READ)` (`OpenOptionsExt`, code sûr) : un Almatter encore ouvert dessus fait échouer la copie au lieu de continuer à écrire dans une base qu'on emporte | Rien à faire : sur Linux et macOS, l'ancien et le nouveau dossier sont le même, aucune copie n'a lieu. `open_unshared` y ouvre le fichier normalement (pas de verrou). |

### Installation

`installer/` (script Inno Setup `Almatter.iss` + `build-installer.ps1`) est entièrement
propre à Windows : publication `win-x64` en Native AOT, installation par utilisateur.
Rien n'y est réutilisable tel quel. Piste macOS : un `.app` signé et notarié dans un
`.dmg`, publié pour `osx-arm64` avec `libalmatter_ffi.dylib`.

**Linux : AppImage (depuis le 2026-12-11).** `packaging/linux/build-appimage.sh` produit
`dist/Almatter-<version>-x86_64.AppImage` (~22 Mo) : cœur Rust en release, app en Native
AOT `linux-x64`, AppDir (exécutable, `libalmatter_ffi.so`, `libSkiaSharp.so`,
`libHarfBuzzSharp.so`, `almatter.desktop`, logo), puis `appimagetool`. Les outils
(`appimagetool` 1.9.1 et le runtime statique `type2-runtime` 20251108, qui n'a pas
besoin de libfuse2, absente d'Ubuntu 22.04 et suivants) sont épinglés par SHA-256.
`packaging/linux/build-in-container.sh` lance ce script dans un conteneur `ubuntu:22.04`
(podman ou docker) sur une copie propre des sources : c'est le système le plus ancien
visé (choix du 2026-12-11 : Ubuntu 22.04, Debian 12, Mint 21 et suivants), et tout ce
qui est compilé sur une machine plus récente exigerait sa glibc. Mesuré : l'exécutable
et le cœur demandent glibc 2.34 au plus (22.04 a 2.35). `.github/workflows/build-appimage.yml`
appelle le même script à chaque étiquette de version, avec une attestation de provenance
comme pour l'installeur Windows. Pas d'entrée dans le menu des applications : l'AppImage
se lance telle quelle.

**Native AOT depuis le 2026-11-25** (`<PublishAot>` dans le csproj) : `dotnet publish`
produit un exécutable natif qui embarque ce qu'il faut de .NET, donc rien à installer à
côté, sur aucun OS. Deux conséquences pour le portage :

- **Une compilation par OS, sur cet OS.** Native AOT ne compile pas d'un système vers un
  autre : le paquet Linux se publie sur Linux, celui de macOS sur un Mac. L'éditeur de
  liens natif de la plateforme est requis — sous Windows les outils C++ de Visual Studio
  (déjà nécessaires à Rust ; `build-installer.ps1` ajoute au PATH le dossier de
  `vswhere.exe`, que l'outil AOT cherche) ; sous Linux `clang` et `zlib1g-dev` ; sous
  macOS les outils en ligne de commande de Xcode.
- **Pas de réflexion.** Tout code chargé dynamiquement par son nom ou sérialisé par
  réflexion casse à l'exécution, pas à la compilation : les avertissements IL2xxx/IL3xxx
  de `dotnet publish` doivent rester à zéro (`build-installer.ps1` s'arrête sur le
  premier). L'interop COM classique (`[ComImport]`) n'existe pas non plus — voir la ligne
  du badge ci-dessus. Les `DllImport` simples, eux, fonctionnent tels quels.

**Mise à jour automatique (depuis le 2026-11-26)** : le cœur Rust télécharge l'installeur
de la nouvelle version et sa signature Ed25519 (`core/almatter-core/src/updates.rs`,
portable), puis l'app lance l'installeur en silencieux (`/SILENT /AUTOUPDATE=1`) et se
ferme ; l'installeur relance Almatter (`[Run]` avec `Check: IsAutoUpdate` dans
`Almatter.iss`). Côté app (`ViewModels/MainViewModel.Updates.cs`, `CanInstallUpdates`),
c'est réservé à Windows et à une copie installée dans `%LOCALAPPDATA%\Programs\Almatter` ;
ailleurs, le bandeau renvoie vers la page GitHub comme avant. L'installeur est écrit sans
marque « provenant d'Internet » : la signature vérifiée remplace la question de
SmartScreen.

Linux (depuis le 2026-12-11) : le cœur télécharge `Almatter-<version>-x86_64.AppImage`
et son `.sig` (`package_name` dans `updates.rs`), vérifiés exactement comme l'installeur.
Seule une copie lancée depuis son AppImage se met à jour (`Services/AppImageUpdate.cs` :
variables `APPIMAGE` et `APPDIR` posées par le runtime, recoupées avec le chemin du
processus). Le clic remplace le fichier AppImage en place (copie à côté sous un nom
caché, droits repris, puis renommage) et lance la nouvelle version avec
`--after-update` : elle attend jusqu'à une minute que l'ancienne libère le verrou
d'instance unique (`SingleInstance.TryClaim`) au lieu de lui passer la main. Chaque
version doit donc publier l'AppImage et sa signature, faite par le même
`tools/sign-update.ps1` sur le PC de l'auteur (la clé reste sous DPAPI, Windows) :
l'outil signe n'importe quel fichier. Piste macOS : Sparkle (qui a sa propre signature
EdDSA) ou le même téléchargement suivi d'un remplacement du `.app`.

`dotnet build` (et donc `build-linux.yml` et le lancement en développement) n'est pas
concerné : il produit toujours une version classique, compilée à la volée.
`installer/test-in-sandbox.ps1` teste l'installation sur un Windows vierge via Windows
Sandbox ; l'équivalent ailleurs serait une VM ou un conteneur propre.

`core/.cargo/config.toml` lie le runtime Visual C++ en statique dans `almatter_ffi.dll`
(section limitée à la cible `x86_64-pc-windows-msvc`, sans effet sur les autres OS). Sur
Linux, l'équivalent à surveiller est la version de glibc de la machine de build : compiler
sur une distribution trop récente rend le `.so` inutilisable sur les machines plus
anciennes visées par le projet (d'où le conteneur `ubuntu:22.04`, voir plus haut).

**TLS : rustls sous Linux, celui du système ailleurs** (`core/almatter-core/Cargo.toml`,
dépendances par cible). Windows (et macOS) gardent `native-tls`, donc SChannel, tenu à
jour par Windows Update. Sous Linux, `native-tls` voulait dire l'OpenSSL du système, dont
le nom de bibliothèque change à chaque version majeure : Ubuntu 22.04 n'a que
`libssl.so.3`, Ubuntu 26.10 que `libssl.so.4` — une même AppImage ne pouvait pas
démarrer sur les deux. rustls (avec aws-lc-rs) est intégré au cœur ; les certificats
restent ceux du système (`rustls-platform-verifier` pour HTTPS, `rustls-native-certs`
pour le WebSocket), donc une racine d'entreprise installée sur la machine reste
reconnue. Le test `untrusted_certificates_are_refused` (ignoré par défaut, il passe par
badssl.com : `cargo test -p almatter-core untrusted -- --ignored`) vérifie sur chaque
système que les certificats expirés, auto-signés, au mauvais nom ou d'une autorité
inconnue sont refusés par l'API, les aperçus de liens et le WebSocket.

## Déjà cross-platform, à ne pas confondre

- **Collage qui conserve les liens** (`Services/LinkAwarePaste.cs`) : passe par le
  presse-papiers d'Avalonia. Le nom du format HTML est choisi par OS (`HTML Format` sous
  Windows, `text/html` sous Linux, `public.html` sous macOS) et lu en octets. Vérifié sous
  Windows avec du HTML écrit comme par un navigateur (UTF-8, accents, tirets, émoji). Sous
  Linux, l'extraction du fragment se replie sur le HTML entier (pas de marqueurs
  `StartFragment`) : vérifié sur Ubuntu 26.10 le 2026-12-11, liens conservés. **Non testé**
  sous macOS.
- **Collage d'images et de fichiers en pièces jointes** (`Services/ClipboardAttachments.cs`) :
  presse-papiers d'Avalonia (`TryGetFilesAsync`, `TryGetBitmapAsync`), image réenregistrée en
  PNG dans `Path.GetTempPath()/Almatter/pasted-images`. Aucun appel Windows. Vérifié sur
  Ubuntu 26.10 (GNOME, Wayland) le 2026-12-11 : capture d'écran collée, un ou deux fichiers
  copiés depuis Nautilus arrivent bien comme fichiers, et le glisser-déposer
  (`MainWindow.axaml.cs`) fonctionne aussi, avec un ou deux fichiers. **Encore à tester** :
  Dolphin/KDE, Finder/macOS, et la règle « image sans texte = image collée » (pour qu'un
  copier depuis Word/Excel reste du texte) avec LibreOffice.
- **Toutes les façons de coller** (`MainWindow.OnComposerPasting`) : Ctrl+V, Maj+Inser et
  « Coller » du clic droit passent par l'événement `TextBox.PastingFromClipboard` d'Avalonia,
  donc par le même traitement (pièces jointes, liens). Vérifié sous Windows le 2026-12-15 avec
  une sonde. Le collage au clic milieu de Linux vient de la sélection primaire, pas du
  presse-papiers : il est laissé à la `TextBox`. **Encore à tester** sous Linux : clic droit ›
  Coller d'une capture d'écran, et clic milieu qui colle toujours le texte sélectionné.
- **Décodage des images d'aperçu de lien** (`ViewModels/CardImageDecoder.cs`) : SkiaSharp,
  livré avec Avalonia sur les trois OS.
- **Suivi du thème clair/sombre du système** (`Services/SystemTheme.cs`) : passe par
  `PlatformSettings.GetColorValues()` d'Avalonia, implémenté sur les trois OS. Seule
  la *teinte de la barre de titre* qui en découle est propre à Windows (ligne ci-dessus).
- **Police de l'interface** : la pile `Segoe UI Variable, Segoe UI, Inter` se replie sur
  Inter (embarqué via `Avalonia.Fonts.Inter`) partout où Segoe est absent, donc macOS et
  Linux rendent correctement sans police à embarquer. Open Sans et Lato, les deux autres
  choix, sont embarquées dans l'app (`Assets/Fonts`) et rendent donc pareil partout. Si un rendu vraiment natif est
  souhaité plus tard, il suffira d'ajouter `-apple-system`/`Cantarell` en tête de pile :
  la police n'est déclarée qu'à deux endroits, l'attribut `FontFamily` de `MainWindow.axaml`
  et celui de `LoginWindow.axaml`, dont tout le reste hérite.
- **Police du code dans les messages** (`Views/MessageInlineText.cs`, `MonospaceFont`) :
  une pile `Cascadia Mono, Consolas, Menlo, DejaVu Sans Mono, Liberation Mono, Courier New`,
  qui prend la première présente — Menlo sur macOS, DejaVu/Liberation sur la plupart des
  Linux. Rien à faire au portage, sauf si une distribution n'a aucune des deux.
- **Émojis sous Linux** (`Models/AppFontChoice.cs`, `LinuxColorEmoji`) : laissé à
  fontconfig, Avalonia prenait DejaVu Sans pour les visages (U+1F600–1F64F), dessinés en
  noir et blanc. Quand « Noto Color Emoji » est installée, elle passe donc en premier
  repli (style d'émoji « Système » seulement ; Twemoji reste prioritaire s'il est choisi).
  Vérifié sur Ubuntu 26.10 le 2026-12-11. Les familles (👨‍👩‍👧) y sortent en silhouettes
  sur fond gris : c'est le dessin de Google depuis 2023, pas un défaut d'Almatter.

## Point d'entrée pour la reprise

Fait le 2026-10-09, depuis Windows : le projet cible `net10.0` (`net11.0` depuis le
2026-12-08), le csproj copie le bon
binaire natif (`.dll`/`.so`/`.dylib`), chaque bloc du tableau ci-dessus est derrière une
vérification de plateforme, et la compilation Linux est vérifiée à chaque envoi.

Fait le 2026-10-17, sur une vraie machine Ubuntu : première exécution hors Windows,
sans correction nécessaire (voir « Premier lancement sous Linux » plus haut).

Reste à faire :

1. ~~Passer en revue les points « à tester » de la section suivante (collage avec liens,
   gestionnaire de fichiers, polices)~~ : fait sur Ubuntu 26.10 le 2026-12-11 (seul
   correctif nécessaire : les émojis en couleur). Restent KDE et macOS.
2. ~~Mémoriser la session~~ : fait sous Linux le 2026-12-11 (trousseau du bureau, sans
   repli sur un fichier). Reste à vérifier sous KDE et Xfce.
3. ~~Écrire l'implémentation Linux de `IDesktopNotifier` (D-Bus)~~ : fait le 2026-12-11,
   vérifié sous GNOME. Pas d'icône permanente dans la zone de notification sous Linux,
   par choix. Si elle était voulue un jour sur un autre OS, `Avalonia.Controls.TrayIcon`
   existe — mais il ne sait pas afficher de notification, d'où l'interface.
4. Mesurer le rendu processeur contre carte graphique avant de choisir le défaut
   (`X11PlatformOptions` dans `Program.cs`, qui ne règle aujourd'hui que Windows).
5. ~~Empaqueter~~ : AppImage construite dans un conteneur `ubuntu:22.04`, avec mise à
   jour automatique signée (2026-12-11, voir « Installation »). Pas encore publiée.

Rien de ce qui précède ne touche au cœur Rust ni à la logique métier des ViewModels —
le travail de portage est localisé à ces quelques points d'intégration OS.
