# Backlog des bugs P2 et P3

Les bugs P0 et P1 sont suivis dans les [issues](https://github.com/TitouxJr/FS_Copilot/issues). Ce fichier garde les autres.

Analyse faite sur la version 1.2.1 (`7b85a16`). Signification de la colonne « État » :

- **Mesuré** : comportement reproduit hors simulateur.
- **Lu** : confirmé en relisant le code.
- **À vérifier** : soupçon, pas encore confirmé.

## P2 : gêne limitée ou risque

| ID | Problème | Où | État |
|---|---|---|---|
| BUG-36 | Chaque variable synchronisée occupe au moins un thread (300 abonnements : 300 threads). À mesurer en vol avec un gros profil. | `Coordinator.cs`, `SimClient.cs`, `P2PNetwork.cs`, `RelayNetwork.cs` | Mesuré |
| BUG-37 | Les erreurs renvoyées par SimConnect ne sont jamais lues (`OnRecvException`). Une écriture refusée par le simulateur n'apparaît donc pas dans les logs. | `SimConnectProducer.cs`, `SimConnectConsumer.cs` | Lu |
| BUG-28 | Mode `--dev` : les logs détaillés ne sont jamais écrits (niveau minimum `Debug`), et la latence simulée n'a pas d'effet, car l'envoi a lieu avant le délai. | `Program.cs`, `DevelopViewModel.cs` | Lu |
| BUG-30 | Deux règles qui lisent la même variable avec des unités différentes reçoivent toutes les deux la première unité. | `SimClient.cs` | Lu |
| BUG-19 | `Skip` et la liste `ignore` sont modifiés par plusieurs threads sans verrou : un écho peut passer, ou un appui se perdre. | `Skip.cs`, `Coordinator.cs` | Lu |
| BUG-21 | Installation : une copie qui échoue est seulement écrite dans les logs. Hors connexion, le téléchargement des profils recommence sans fin. | `Installer.cs`, `Updater.cs` | Lu |
| BUG-24 | Un moteur JavaScript est créé à chaque évaluation. Un événement `K:` d'une seule lettre provoque une erreur. | `Definitions.cs` | Lu |
| BUG-25 | Module WASM : longitude mal interpolée au passage du 180e méridien, et variable `NaN` renvoyée à chaque image. | `interpolators.h`, `var_watcher.h` | Lu |
| BUG-29 | Écrans HTML : touches ignorées dans les champs de saisie, éléments SVG non suivis. | `events.js` | Lu |
| BUG-39 | Une valeur très petite part en notation scientifique (`1E-05`) dans les commandes RPN. Reste à savoir si le simulateur la comprend. | `Definitions.cs` | À vérifier |
| BUG-04 | 12 octets lus au-delà des données SimConnect reçues, sans effet visible connu. **Ne pas modifier ces structures** : elles entrent dans la signature réseau. | `Physics.cs`, `Surfaces.cs` | Lu |
| BUG-14 | Module WASM : longueur et fin des chaînes reçues non contrôlées. L'application envoie toujours des chaînes terminées. | `wasm_module.cpp` | Lu |
| BUG-15 | 24 avertissements de trimming. Les versions officielles sont publiées avec ce réglage : c'est un risque, pas une panne constatée. | `Codecs.cs`, `SimConnectExtensions.cs`, `ViewLocator.cs` | Lu |

## P3 : cas rares et entretien

| ID | Problème | Où | État |
|---|---|---|---|
| BUG-16 | Mode `--dev` : arrêter l'enregistrement n'arrête pas le flux SimConnect. | `SimClient.cs` | Lu |
| BUG-17 | Fermeture : tâches de fond non attendues et services non libérés. | `SimConnectConsumer.cs`, `SimConnectProducer.cs`, `App.axaml.cs` | Lu |
| BUG-20 | Relais : les messages de contrôle ne sont pas rendus à la réserve de LiteNetLib. | `RelayNetwork.cs` | Lu |
| BUG-22 | Un refus de version en direct s'affiche comme un simple échec si le relais échoue ensuite. | `HybridNetwork.cs` | Lu |
| BUG-26 | Serveur : certaines attentes ne s'annulent pas à l'arrêt. | `StatsWebSocketEndpoint.cs` | Lu |
| BUG-27 | Le lecteur est libéré pendant la lecture du son de connexion. | `UiSounds.cs` | À vérifier |
| BUG-31 | `BoolOrNull` renvoie `null` au lieu de `false`. Fonction inutilisée aujourd'hui. | `JsonExtensions.cs` | Lu |
| BUG-32 | `QualityToBrush` renvoie une couleur au lieu d'un booléen quand la valeur manque. | `ValueConverters.cs` | Lu |
| BUG-33 | Après un changement rapide d'avion, une réponse tardive peut afficher l'alerte de mise à jour du profil précédent. | `MainViewModel.cs` | Lu |
| BUG-34 | Le décodeur accepte un type date que l'encodeur n'envoie jamais. | `Coordinator.cs` | Lu |
| BUG-35 | Module WASM : l'avion n'est pas dégelé au déchargement du module, et le dernier octet de `FSC_READY` n'est pas initialisé. | `wasm_module.cpp` | Lu |
| BUG-38 | YamlDotNet 16.3.0 est signalé vulnérable (GHSA-r5w3-c3gf-w53h), mais l'application n'utilise pas la fonction concernée. | `FsCopilot.csproj` | Lu |
