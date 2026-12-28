# Runner privé sur le Rebond

## État de la livraison

Le [guide d’exploitation](../deploy/runner/README.md) décrit le contrat livré. Les sections de conception ci-dessous incluent des évolutions possibles. L’accès humain est limité au même opérateur Keycloak pour la lecture et les actions. Une coupure de l’API laisse le playbook tourner. L’arrêt du service interrompt la tentative et le journal permet de remonter son état au redémarrage. Une unité systemd autonome par tentative reste à étudier. Le runner lance ansible-playbook avec ArgumentList. Les adaptateurs Git et inventaire conservent leurs scripts POSIX locaux. Le protocole HTTP ne transporte aucune commande shell.

Implémentation basée sur multi-replica. Un opérateur, un Rebond, un Run actif. Le Rebond ouvre les connexions HTTPS vers l’API. Kubernetes ne détient aucune clé SSH du Rebond. Garder la console et le SSH humain de secours.

## État livré

Le guide de [mise en service](../deploy/runner/README.md) décrit les paramètres effectifs. L’API signe les octets JSON en ECDSA P-256 avec SHA-256. RunId sert de nonce. L’audience identifie le déploiement et la version de politique. Le Rebond fixe localement le dépôt, le SHA complet, les cibles et les playbooks. Les profils planifiés sont définis sur le Rebond ou signés avec une passkey qu’il vérifie. Le mTLS et la confirmation WebAuthn par Run restent des extensions possibles.

## 1. Réduire les privilèges

Retirer les Brouillons, l’édition de l’inventaire, les jetons de publication, les worktrees et les routes de modification. Conserver la lecture des anciens Runs et refuser toute répétition de Brouillon, y compris via API. Geler les soumissions, exporter les modifications non poussées et traiter les anciens Runs en attente avant mise à niveau. Ne supprimer aucune donnée automatiquement.

Git est la seule source du code. L’API affiche l’instantané publié par le Rebond. Le runner possède localement l’URL, la branche protégée, les clés hôtes vérifiées et une identité Git en lecture seule. Sous le verrou de RepositorySynchronizer, vérifier que le SHA approuvé correspond à la tête distante et à la copie exécutée. Refuser un instantané périmé, un changement de tête ou des modifications locales. Utiliser une copie propre, avec secrets et configuration sensible hors du clone. Inclure inventaire, dépendances et version de politique dans la revue. Un accès en écriture à Git ou une dépendance mutable reste un risque.

## 2. Séparer identité, autorisation et transport

Keycloak authentifie l’utilisateur. Vérifier issuer, audience, signature, durée et rôle de lancement sur soumission, répétition et annulation. Identifier l’opérateur par (iss, sub). Si le realm impose une passkey, vérifier la politique effective de réauthentification et les claims de fraîcheur et de niveau émis. Une session SSO peut être réutilisée. Aucun JWT de session ni refresh token dans la file. L’échange de jetons reste facultatif.

Pour protéger la file contre un accès en écriture MongoDB, signer chaque autorisation avant insertion avec une clé privée hors base, accessible à la seule API. Vérifier sur le Rebond avec une clé publique provisionnée hors bande. Utiliser ECDSA avec une clé publique locale fixe, sans choix d’algorithme par le message. Signer les octets du manifeste et exécuter exclusivement les champs vérifiés. Ne jamais signer automatiquement des lignes déjà présentes dans la file.

Le manifeste comprend audience, RunId, iss, sub, SHA complet, playbook, Limit, Check, Diff et expiration. Consommer le nonce et le RunId dans une transaction SQLite durable avant création du processus. Toute répétition exige une nouvelle approbation. Vérifier les cibles et options contre la politique locale. Aucun argument libre, script ou chemin choisi par le serveur. L’écriture en base permet encore de supprimer ou retarder des travaux et falsifier leur historique.

### Approbation des révisions par passkey

Le Rebond applique déjà ce modèle aux nouvelles révisions Git. Voir `deploy/runner/README.md`, section Approve new revisions. La vérification tient en une classe, `PasskeyVerifier`, sur les primitives de .NET : le Rebond détient les accès aux machines, une bibliothèque WebAuthn complète y ajouterait des dépendances surtout utiles à l’enregistrement et aux attestations. L’approbation de chaque Run, décrite ci-dessous, reste une option.

### Option renforcée pour une API compromise

Une API qui possède la clé de signature peut produire un ordre valide. Pour les Runs sensibles, exiger en plus une approbation humaine vérifiable sur le Rebond. Enregistrer une passkey dédiée à l’application, avec clé publique et identifiant validés hors bande sur le Rebond. L’ajout, la récupération et la rotation nécessitent une action humaine indépendante de MongoDB et de l’API.

1. Le runner récupère les demandes en attente sans les réserver. Il valide le manifeste, génère un nonce aléatoire et conserve localement une demande à durée courte.
2. L’interface montre la révision, le playbook, les options et les cibles. Le challenge WebAuthn lie un préfixe de domaine, le nonce et l’empreinte des octets exacts du manifeste, avec encodage non ambigu.
3. Vérifier sur le Rebond avec une bibliothèque WebAuthn la signature, le type, l’origine HTTPS exacte, le RP ID, le challenge, la présence et la vérification utilisateur requise. Lier la clé à l’opérateur. Refuser toute preuve expirée, modifiée ou rejouée. Une passkey synchronisée peut avoir un compteur nul.
4. Un frontend compromis peut présenter un résumé trompeur. Pour résister à ce scénario, afficher et approuver le manifeste sur un poste de confiance ou en SSH humain sur le Rebond. La clé déjà enregistrée pour Keycloak reste dédiée au login. Tester le domaine interne, le navigateur, la confiance TLS et le gestionnaire de passkeys avant adoption.

Pour les [Runs planifiés](../deploy/runner/README.md#scheduled-runs), le Rebond demande la signature du créneau courant sous une identité de service distincte. Il recalcule le RunId à partir du profil local complet, de l’audience et du créneau UTC, puis vérifie la révision, le playbook et les options avant le démarrage. La pause en base ne révoque pas cette autorisation locale. Une création, une modification ou une suppression depuis l’interface est signée par passkey pour une version précise des planifications. L’API la relaie, le Rebond la vérifie avec ses listes locales et l’enregistre dans son journal.

## 3. File persistante et résilience

Conserver MongoDB et SignalR. Extraire l’exécution de RunLauncher vers un Worker .NET sous systemd. Réutiliser les mises à jour conditionnelles de multi-replica. ClaimNextQueuedAsync passe directement à Running et RecoverAsync suppose la mort de l’exécuteur. Remplacer ces deux comportements pour les Runs du runner.

- Collection runner_runs_v2 séparée. L’ancienne image ignore les nouveaux statuts sérialisés en chaînes. La nouvelle API unifie les lectures. La signature est créée avant insertion en état Queued.
- POST acquire en attente longue de 20 secondes, avec reprise différée et aléatoire. Réserver atomiquement le plus ancien Run éligible. Index unique partiel sur Active. Une réservation reste Queued avec Active vrai et Attempt unique. Renvoyer la même réservation après perte de réponse.
- Le premier POST progress valide le démarrage conditionnel sur RunId et Attempt. Vérifier à nouveau localement avant lancement. Une réservation non démarrée peut être annulée. Annuler conditionnellement avant start, sinon mémoriser CancelRequested. Après start, aucune relance automatique.
- Journal SQLite, verrou local, unité supervisée par tentative. Si le démarrage ou le résultat est incertain, suspendre la file et rapprocher les états. Heartbeat à chaque fragment ou après 1,5 seconde sans sortie. Après trente secondes sans nouvelles, indiquer contact perdu. Continuer l’exécution hors ligne. À la reconnexion, rapprocher la tentative, transmettre les logs et traiter une annulation éventuelle. Prévoir un arrêt local de secours.
- Persister les fragments ANSI expurgés avant envoi. Dédupliquer par RunId, AttemptId et séquence. Confirmer le dernier numéro contigu avant purge locale. Diffuser par SignalR après persistance. Détail REST pour la reprise. Finaliser une seule fois après réception complète avec code retour et PLAY RECAP. Limiter le volume par Run et surveiller le disque.

## 4. Retirer SSH et basculer

Déplacer les opérations Git, la collecte des facts et l’exécution Ansible sur le Rebond. Publier des instantanés horodatés expurgés. Préserver la consultation pendant un Run. Utiliser des commandes locales typées avec ArgumentList. Ne jamais proposer de shell distant.

Avant la PKI, valider la chaîne TLS et le nom du serveur avec une confiance dédiée si nécessaire. Authentifier le runner avec un secret individuel révocable fourni par systemd, limité aux routes runner. Prévoir rotation puis mTLS. Vérifier les timeouts ingress et l’absence de redirection SSO interactive.

Tester en observation, geler les soumissions, drainer les Runs et arrêter les anciens consommateurs. Avant activation, révoquer la clé SSH du cluster, fermer les sessions résiduelles et retirer le secret du chart. Bloquer les connexions entrantes du cluster. Vérifier les accès humains. En cas d’incident, suspendre les acquisitions et reprendre manuellement après rapprochement. Ne pas restaurer l’ancienne clé lors d’un rollback.

## 5. Scénarios de validation avant production

- Deux réplicas, double acquisition, perte de réponse, annulation pendant réservation, ancien bail.
- Insertion MongoDB sans signature, cible modifiée, replay après restauration Mongo, mauvaise audience, changement de clé non autorisé et expiration du manifeste.
- SHA modifié, ancien Brouillon en file, répétition historique, secret manquant et tentative de lecture hors du dépôt.
- Coupure API puis redémarrage pendant un Run de laboratoire, une seule exécution, logs complets, disque plein, ancien pod incapable de lancer un Run et historique lisible.

## Transport

MongoDB fait déjà office de file. Un broker supplémentaire imposerait de coordonner deux persistances. Pour plusieurs pools, réévaluer RabbitMQ avec Rebus ou le client officiel. Kafka conviendrait à la diffusion d’événements indépendants. Rejouer ces événements ne doit jamais relancer un playbook.
