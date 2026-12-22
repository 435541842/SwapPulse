FROM rabbitmq:4.2-alpine
RUN rabbitmq-plugins enable --offline rabbitmq_management rabbitmq_prometheus
COPY cluster.conf /etc/rabbitmq/conf.d/40-cluster.conf
