FROM prom/alertmanager:v0.28.1
COPY *.yaml /etc/alertmanager/
COPY start.sh /startup.sh
ENTRYPOINT ["/bin/sh","/startup.sh"]
