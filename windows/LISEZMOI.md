# PrintBar Windows

Avancement des imprimantes 3D (API CosmOS) dans la barre des tâches Windows 11, entre le widget météo et le bouton Démarrer.

## Installation / mise à jour

1. Quitter la version en cours : clic droit sur l'anneau près de l'horloge › **Quitter**.
2. Remplacer `PrintBar.exe` (garder ton `printbar.json`), puis lancer `PrintBar.exe`.
3. Au premier lancement, SmartScreen peut bloquer l'exe (non signé) : « Informations complémentaires » › « Exécuter quand même ».

Rien à installer : .NET Framework 4.8 est déjà présent dans Windows 10/11.

## Utilisation

- **Un segment par machine** : nom, %, barre, temps restant et heure de fin.
- **Survol** d'une machine : carte de détail (progression, couches, temps, températures, modèle, SN, logiciel).
- **Clic** sur une machine : ouvre `http://<ip>/mission-control-viewer/`.
- **Glisser-déposer** une machine dans la barre : la réordonne. L'ordre est enregistré dans `printbar.json` et la barre passe en ordre manuel ; menu › *Machines actives en premier* pour revenir au tri automatique. Échap pendant le glisser : annule.
- **Beaucoup de machines** : anneaux compacts quand les segments ne tiennent pas, puis indicateur « +N » (point bleu si l'une d'elles imprime). Survol de « +N » : liste de toutes les machines ; clic sur « +N » : liste épinglée (fermée par un clic ailleurs, un 2e clic ou Échap).
- **Menu (clic droit)** : diagnostic de position, Mission Control d'une machine, *Rechercher des machines sur le réseau…*, tri, configuration, lancement au démarrage, quitter.

## Rechercher des machines sur le réseau

Menu › *Rechercher des machines sur le réseau…* : la fenêtre propose les sous-réseaux /24 des cartes réseau du PC (modifiables) et interroge chaque adresse (`/api/version`, puis `/api/machine/device` ou `/api/machine/profile`).
Plages acceptées, séparées par « ; » : `10.0.0.0/24`, `10.0.0.100-200`, `10.0.0.166` (4096 adresses max, préfixe /20 minimum).
Les machines trouvées s'affichent avec modèle, SN et logiciel ; celles déjà configurées sont grisées. *Ajouter la sélection* les ajoute à `printbar.json` (sans nom : affichage « IP · fin du SN »).

## printbar.json

```json
{
  "Printers": [
    { "Name": "SNDTv2 Coco", "Mode": "cosmos", "Url": "http://10.0.0.221" },
    { "Name": "", "Mode": "cosmos", "Url": "http://10.0.0.233" }
  ],
  "PollMs": 2000,
  "Idle": "dim",
  "Notify": true,
  "PrinterWidth": 170,
  "Compact": "auto",
  "Sort": "priority"
}
```

Par machine : `Name` (vide = « IP · fin du SN »), `Mode` (`cosmos`, `moonraker` ou `mock`), `Url`, `ClickUrl` (vide = `/mission-control-viewer/`), `ApiKey`, `TimeUnit` (`auto`, `s`, `min`).
Options : `PollMs` (ms), `Idle` (`dim` grisée / `hide` masquée au repos), `Notify`, `PrinterWidth` (px à 100 %), `Compact` (`auto`, `always`, `never`), `Sort` (`priority` actives en premier / `manual` ordre du fichier).

PrintBar réécrit ce fichier quand on réordonne ou ajoute des machines ; l'original est copié une fois en `printbar.json.bak`.
`printbar.log` (à côté de l'exe) contient les erreurs et diagnostics.

## Compatibilité CosmOS

- Logiciel récent (2.x) : SN via `/api/machine/device`, températures avec consignes (`heaters`).
- Ancien logiciel (1.5.x) : SN via `/api/machine/profile` (`serial_number`), températures sans consignes (pas d'état « Chauffe »).
- `print_time` et `eta` sont en minutes (déduit automatiquement, `TimeUnit` pour forcer).

## Compiler

- Windows : `dotnet build windows/PrintBar.csproj -c Release`
- Linux (compilation croisée) : `windows/build.sh` (SDK .NET + Mono pour les assemblies de référence)
- GitHub Actions : chaque push sur `main` touchant `windows/` publie une release `windows-vX.Y` avec `PrintBar-Windows-vX.Y.zip`.
