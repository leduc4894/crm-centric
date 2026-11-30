ARG BASE_IMAGE
FROM ${BASE_IMAGE}
USER 0
RUN rm -f /opt/keycloak/data/import/crm-local-realm.json
COPY --chmod=0444 infra/stage/crm-demo-realm.json /opt/keycloak/data/import/crm-demo-realm.json
COPY --chmod=0555 infra/stage/keycloak.sh /usr/local/bin/stage-keycloak.sh
ARG LOCAL_UID=1000
ARG LOCAL_GID=1000
USER ${LOCAL_UID}:${LOCAL_GID}
ENTRYPOINT ["/usr/local/bin/stage-keycloak.sh"]
