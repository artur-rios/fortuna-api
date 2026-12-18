#include "../include/fortuna_core.h"

int main(void) {
    char *response = NULL;
    int status = fortuna_capabilities("{}", &response);
    if (response != NULL) {
        fortuna_string_free(response);
    }
    if (status != FORTUNA_STATUS_OK) {
        return 1;
    }

    /* A route export answers that the core is not initialized, without failing the call. */
    response = NULL;
    status = fortuna_api_transactions_by_id_reconcile_post("{}", &response);
    if (response != NULL) {
        fortuna_string_free(response);
    }
    return status == FORTUNA_STATUS_NOT_INITIALIZED ? 0 : 1;
}
