# Issuer preparation may create one immutable KV v2 version and read it back.
# It cannot enumerate, overwrite, delete, undelete or destroy stored material.
path "integration/data/+/+/challenge" {
  capabilities = ["create", "read"]
}
path "integration/data/+/+/issuer-client" {
  capabilities = ["create", "read"]
}
path "integration/metadata/*" {
  capabilities = ["deny"]
}
path "integration/delete/*" {
  capabilities = ["deny"]
}
path "integration/undelete/*" {
  capabilities = ["deny"]
}
path "integration/destroy/*" {
  capabilities = ["deny"]
}
path "auth/token/renew-self" {
  capabilities = ["update"]
}
path "auth/token/revoke-self" {
  capabilities = ["update"]
}
path "sys/capabilities-self" {
  capabilities = ["update"]
}
