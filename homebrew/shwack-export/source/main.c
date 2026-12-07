// Shwack Export : écrit la liste des jeux installés (et leurs données de contrôle, langues comprises)
// dans sdmc:/switch/shwack/installed-games.json, pour que Shwack Updater l'affiche sur le PC.
// Lecture seule côté console : rien n'est modifié, aucun réseau.

#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <switch.h>

#define OUT_DIR  "sdmc:/switch/shwack"
#define OUT_FILE OUT_DIR "/installed-games.json"
#define OUT_TMP  OUT_FILE ".tmp"
#define PAGE     64
#define MAX_META 64

static const char B64[] = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

static void write_base64(FILE *f, const u8 *data, size_t len)
{
    for (size_t i = 0; i < len; i += 3) {
        u32 n = (u32)data[i] << 16;
        if (i + 1 < len) n |= (u32)data[i + 1] << 8;
        if (i + 2 < len) n |= data[i + 2];
        fputc(B64[(n >> 18) & 63], f);
        fputc(B64[(n >> 12) & 63], f);
        fputc(i + 1 < len ? B64[(n >> 6) & 63] : '=', f);
        fputc(i + 2 < len ? B64[n & 63] : '=', f);
    }
}

static void wait_and_exit(PadState *pad)
{
    printf("\nAppuie sur + pour quitter.\n");
    consoleUpdate(NULL);
    while (appletMainLoop()) {
        padUpdate(pad);
        if (padGetButtonsDown(pad) & HidNpadButton_Plus) break;
        consoleUpdate(NULL);
    }
}

int main(void)
{
    consoleInit(NULL);
    padConfigureInput(1, HidNpadStyleSet_NpadStandard);
    PadState pad;
    padInitializeDefault(&pad);

    printf("Shwack Export " APP_VERSION "\n");
    printf("Liste des jeux installes et de leurs langues.\n\n");
    consoleUpdate(NULL);

    Result rc = nsInitialize();
    if (R_FAILED(rc)) {
        printf("Erreur : service ns indisponible (0x%x).\n", rc);
        wait_and_exit(&pad);
        consoleExit(NULL);
        return 1;
    }

    mkdir("sdmc:/switch", 0777);
    mkdir(OUT_DIR, 0777);
    FILE *f = fopen(OUT_TMP, "w");
    if (!f) {
        printf("Erreur : impossible d'ecrire %s\n", OUT_TMP);
        nsExit();
        wait_and_exit(&pad);
        consoleExit(NULL);
        return 1;
    }

    NsApplicationRecord *records = malloc(sizeof(NsApplicationRecord) * PAGE);
    NsApplicationControlData *control = malloc(sizeof(NsApplicationControlData));
    NsApplicationContentMetaStatus *metas = malloc(sizeof(NsApplicationContentMetaStatus) * MAX_META);
    if (!records || !control || !metas) {
        printf("Erreur : memoire insuffisante.\n");
        fclose(f);
        nsExit();
        wait_and_exit(&pad);
        consoleExit(NULL);
        return 1;
    }

    fprintf(f, "{\n  \"format\": 1,\n  \"tool\": \"shwack-export " APP_VERSION "\",\n  \"games\": [");

    int total = 0, withControl = 0;
    s32 offset = 0;
    for (;;) {
        s32 count = 0;
        rc = nsListApplicationRecord(records, PAGE, offset, &count);
        if (R_FAILED(rc) || count <= 0) break;

        for (s32 i = 0; i < count; i++) {
            u64 id = records[i].application_id;
            fprintf(f, "%s\n    {\"id\": \"%016lX\"", total == 0 ? "" : ",", id);

            // Contenus installés : jeu de base, mises à jour, DLC, avec leur version et leur emplacement.
            s32 metaCount = 0;
            if (R_SUCCEEDED(nsListApplicationContentMetaStatus(id, 0, metas, MAX_META, &metaCount))) {
                fprintf(f, ", \"contents\": [");
                for (s32 m = 0; m < metaCount; m++)
                    fprintf(f, "%s{\"type\": %u, \"version\": %u, \"storage\": %u, \"id\": \"%016lX\"}",
                            m == 0 ? "" : ", ", metas[m].meta_type, metas[m].version, metas[m].storageID,
                            metas[m].application_id);
                fprintf(f, "]");
            }

            // Données de contrôle (NACP) de la version installée : nom, version affichée, langues.
            u64 size = 0;
            memset(control, 0, sizeof(*control));
            rc = nsGetApplicationControlData(NsApplicationControlSource_Storage, id, control, sizeof(*control), &size);
            if (R_SUCCEEDED(rc) && size >= sizeof(control->nacp)) {
                fprintf(f, ", \"nacp\": \"");
                write_base64(f, (const u8 *)&control->nacp, sizeof(control->nacp));
                fprintf(f, "\"");
                withControl++;
            } else {
                fprintf(f, ", \"error\": \"0x%x\"", rc);
            }
            fprintf(f, "}");

            total++;
            printf("\r%d jeu(x) lu(s)...", total);
            consoleUpdate(NULL);
        }
        offset += count;
        if (count < PAGE) break;
    }

    fprintf(f, "\n  ]\n}\n");
    fclose(f);
    free(records);
    free(control);
    free(metas);
    nsExit();

    remove(OUT_FILE);
    if (rename(OUT_TMP, OUT_FILE) != 0) {
        printf("\nErreur : impossible de finaliser %s\n", OUT_FILE);
    } else {
        printf("\n\nTermine : %d jeu(x), dont %d avec leurs langues.\n", total, withControl);
        printf("Fichier : %s\n\n", OUT_FILE);
        printf("Remets la carte SD dans le PC, puis dans Shwack :\n");
        printf("onglet Jeux > \"Jeux installes\".\n");
    }

    wait_and_exit(&pad);
    consoleExit(NULL);
    return 0;
}
