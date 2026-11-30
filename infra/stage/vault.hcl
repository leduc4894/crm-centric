ui = false
disable_mlock = true
api_addr = "https://vault.crm-demo.internal:8200"
cluster_addr = "https://vault.crm-demo.internal:8201"
storage "raft" {
  path = "/vault/data"
  node_id = "crm-demo-vault"
}
listener "tcp" {
  address = "0.0.0.0:8200"
  cluster_address = "0.0.0.0:8201"
  tls_cert_file = "/vault/tls/server.pem"
  tls_key_file = "/vault/tls/server-key.pem"
  tls_min_version = "tls12"
}
