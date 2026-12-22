FROM postgres:17-alpine
RUN apk add --no-cache python3 py3-pip py3-psycopg2 py3-psutil py3-yaml py3-urllib3 \
 && python3 -m venv --system-site-packages /opt/patroni \
 && /opt/patroni/bin/pip install --no-cache-dir 'patroni[etcd3]==4.1.3' \
 && /opt/patroni/bin/patroni --version
ENV PATH="/opt/patroni/bin:${PATH}"
COPY patroni.yml /etc/patroni.yml
COPY init-db.sh /usr/local/bin/init-db
COPY archive-wal /usr/local/bin/archive-wal
COPY backup /usr/local/bin/backup
USER postgres
ENTRYPOINT ["patroni","/etc/patroni.yml"]
